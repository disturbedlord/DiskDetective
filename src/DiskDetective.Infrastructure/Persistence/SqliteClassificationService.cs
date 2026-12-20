using Dapper;
using DiskDetective.Core.Classification;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Infrastructure.Persistence;

/// <summary>
/// SQLite-backed implementation of <see cref="IFileClassificationService"/>.
/// Persists configurable rules in <c>classification_rules</c> and per-scan results in
/// <c>scan_classifications</c>, updating <c>file_entries.classification</c>/<c>confidence</c>
/// in sync within a single transaction.
/// </summary>
public sealed class SqliteClassificationService : IFileClassificationService
{
    private const long DefaultMinCandidateBytes = 1024L * 1024L; // 1 MB
    private const int MaxCandidateDirectories = 8000;
    private const int MaxCandidateFiles = 5000;
    private const int MaxStoredUnknownItems = 200;

    private readonly SqliteConnectionFactory _factory;
    private readonly ClassificationEngine _engine;
    private readonly ILogger<SqliteClassificationService> _logger;
    private bool _builtInSeeded;
    private readonly SemaphoreSlim _seedLock = new(1, 1);

    public SqliteClassificationService(
        SqliteConnectionFactory factory,
        ClassificationEngine engine,
        ILogger<SqliteClassificationService> logger)
    {
        _factory = factory;
        _engine = engine;
        _logger = logger;
    }

    public ClassificationResult ClassifySingle(
        ClassificationContext context,
        IReadOnlyList<ClassificationRuleDefinition> activeRules) =>
        _engine.Classify(context, activeRules);

    public async Task<IReadOnlyList<ClassificationRuleDefinition>> GetRulesAsync(CancellationToken ct = default)
    {
        await EnsureBuiltInRulesSeededAsync(ct).ConfigureAwait(false);
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<RuleRow>(
            """
            SELECT rule_id, name, description, category, pattern_kind, pattern,
                   required_parent_path, min_age_days, applies_to_dirs, applies_to_files,
                   can_delete_directly, confidence, reason, consequences, recommended_action,
                   suggested_command, is_built_in, is_enabled, priority
            FROM classification_rules
            ORDER BY priority DESC, is_built_in DESC, name ASC;
            """).ConfigureAwait(false);

        return rows.Select(ToRuleDefinition).ToList();
    }

    public async Task SaveCustomRuleAsync(ClassificationRuleDefinition rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        await EnsureBuiltInRulesSeededAsync(ct).ConfigureAwait(false);

        ClassificationEngine.ValidateCustomRule(rule);

        var ruleId = string.IsNullOrWhiteSpace(rule.RuleId) || rule.IsBuiltIn
            ? $"custom.{Guid.NewGuid():N}"
            : rule.RuleId.Trim();

        // Clamp custom rules below built-in Protected guards (900+).
        var priority = Math.Clamp(rule.Priority, 1, 899);
        var canDelete = rule.Category != DeletabilityCategory.Protected && rule.CanDeleteDirectly;
        var confidence = Math.Clamp(rule.Confidence, 0.1, 0.99);

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            """
            INSERT INTO classification_rules (
                rule_id, name, description, category, pattern_kind, pattern,
                required_parent_path, min_age_days, applies_to_dirs, applies_to_files,
                can_delete_directly, confidence, reason, consequences, recommended_action,
                suggested_command, is_built_in, is_enabled, priority
            ) VALUES (
                @RuleId, @Name, @Description, @Category, @PatternKind, @Pattern,
                @RequiredParentPath, @MinAgeDays, @AppliesToDirs, @AppliesToFiles,
                @CanDeleteDirectly, @Confidence, @Reason, @Consequences, @RecommendedAction,
                @SuggestedCommand, 0, @IsEnabled, @Priority
            )
            ON CONFLICT(rule_id) DO UPDATE SET
                name = excluded.name,
                description = excluded.description,
                category = excluded.category,
                pattern_kind = excluded.pattern_kind,
                pattern = excluded.pattern,
                required_parent_path = excluded.required_parent_path,
                min_age_days = excluded.min_age_days,
                applies_to_dirs = excluded.applies_to_dirs,
                applies_to_files = excluded.applies_to_files,
                can_delete_directly = excluded.can_delete_directly,
                confidence = excluded.confidence,
                reason = excluded.reason,
                consequences = excluded.consequences,
                recommended_action = excluded.recommended_action,
                suggested_command = excluded.suggested_command,
                is_enabled = excluded.is_enabled,
                priority = excluded.priority
            WHERE classification_rules.is_built_in = 0;
            """,
            new
            {
                RuleId = ruleId,
                Name = rule.Name.Trim(),
                Description = (rule.Description ?? string.Empty).Trim(),
                Category = (int)rule.Category,
                PatternKind = (int)rule.PatternKind,
                Pattern = rule.Pattern.Trim(),
                RequiredParentPath = string.IsNullOrWhiteSpace(rule.RequiredParentPathContains) ? null : rule.RequiredParentPathContains.Trim(),
                MinAgeDays = rule.MinAgeDays,
                AppliesToDirs = rule.AppliesToDirectories ? 1 : 0,
                AppliesToFiles = rule.AppliesToFiles ? 1 : 0,
                CanDeleteDirectly = canDelete ? 1 : 0,
                Confidence = confidence,
                Reason = string.IsNullOrWhiteSpace(rule.Reason) ? "Matched user-defined classification rule." : rule.Reason.Trim(),
                Consequences = string.IsNullOrWhiteSpace(rule.Consequences) ? "Review carefully before deleting." : rule.Consequences.Trim(),
                RecommendedAction = string.IsNullOrWhiteSpace(rule.RecommendedAction) ? "Inspect item before taking action." : rule.RecommendedAction.Trim(),
                SuggestedCommand = string.IsNullOrWhiteSpace(rule.SuggestedCommand) ? null : rule.SuggestedCommand.Trim(),
                IsEnabled = rule.IsEnabled ? 1 : 0,
                Priority = priority
            }).ConfigureAwait(false);
    }

    public async Task SetRuleEnabledAsync(string ruleId, bool isEnabled, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return;
        }

        await EnsureBuiltInRulesSeededAsync(ct).ConfigureAwait(false);
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        // Built-in Protected rules cannot be disabled.
        var row = await conn.QueryFirstOrDefaultAsync<RuleRow>(
            "SELECT * FROM classification_rules WHERE rule_id = @ruleId;",
            new { ruleId }).ConfigureAwait(false);
        if (row is null)
        {
            return;
        }

        if (row.IsBuiltIn != 0 && (DeletabilityCategory)row.Category == DeletabilityCategory.Protected && !isEnabled)
        {
            throw new InvalidOperationException("Built-in Protected rules cannot be disabled for safety reasons.");
        }

        await conn.ExecuteAsync(
            "UPDATE classification_rules SET is_enabled = @enabled WHERE rule_id = @ruleId;",
            new { enabled = isEnabled ? 1 : 0, ruleId }).ConfigureAwait(false);
    }

    public async Task DeleteCustomRuleAsync(string ruleId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return;
        }

        await EnsureBuiltInRulesSeededAsync(ct).ConfigureAwait(false);
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var deleted = await conn.ExecuteAsync(
            "DELETE FROM classification_rules WHERE rule_id = @ruleId AND is_built_in = 0;",
            new { ruleId }).ConfigureAwait(false);

        if (deleted == 0)
        {
            throw new InvalidOperationException("Built-in rules cannot be deleted. Disable non-protected rules instead.");
        }
    }

    public async Task<ClassificationSummary?> GetSummaryAsync(long scanSessionId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = (await conn.QueryAsync<SummaryBucketRow>(
            """
            SELECT classification,
                   COUNT(*) AS item_count,
                   COALESCE(SUM(allocated_size), 0) AS total_bytes,
                   COALESCE(SUM(CASE WHEN is_stale_build = 1 THEN 1 ELSE 0 END), 0) AS stale_count,
                   COALESCE(SUM(CASE WHEN is_stale_build = 1 THEN allocated_size ELSE 0 END), 0) AS stale_bytes,
                   MAX(classified_at) AS classified_at
            FROM scan_classifications
            WHERE scan_session_id = @scanSessionId
            GROUP BY classification;
            """,
            new { scanSessionId }).ConfigureAwait(false)).ToList();

        if (rows.Count == 0)
        {
            return null;
        }

        long safeBytes = 0, reviewBytes = 0, protectedBytes = 0, unknownBytes = 0, staleBytes = 0;
        int safeCount = 0, reviewCount = 0, protectedCount = 0, unknownCount = 0, staleCount = 0;
        long? maxClassifiedAt = null;

        foreach (var r in rows)
        {
            staleBytes += r.StaleBytes;
            staleCount += (int)r.StaleCount;
            if (r.ClassifiedAt.HasValue && (!maxClassifiedAt.HasValue || r.ClassifiedAt.Value > maxClassifiedAt.Value))
            {
                maxClassifiedAt = r.ClassifiedAt.Value;
            }

            switch ((DeletabilityCategory)r.Classification)
            {
                case DeletabilityCategory.SafeToDelete:
                    safeBytes = r.TotalBytes;
                    safeCount = (int)r.ItemCount;
                    break;
                case DeletabilityCategory.ReviewBeforeDeleting:
                    reviewBytes = r.TotalBytes;
                    reviewCount = (int)r.ItemCount;
                    break;
                case DeletabilityCategory.Protected:
                    protectedBytes = r.TotalBytes;
                    protectedCount = (int)r.ItemCount;
                    break;
                default:
                    unknownBytes = r.TotalBytes;
                    unknownCount = (int)r.ItemCount;
                    break;
            }
        }

        return new ClassificationSummary(
            scanSessionId,
            safeBytes, safeCount,
            reviewBytes, reviewCount,
            protectedBytes, protectedCount,
            unknownBytes, unknownCount,
            staleBytes, staleCount,
            maxClassifiedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(maxClassifiedAt.Value).UtcDateTime : null);
    }

    public async Task<ClassificationSummary> ClassifyScanAsync(
        long scanSessionId,
        bool forceReclassify = false,
        CancellationToken ct = default)
    {
        await EnsureBuiltInRulesSeededAsync(ct).ConfigureAwait(false);

        if (!forceReclassify)
        {
            var existing = await GetSummaryAsync(scanSessionId, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }
        }

        var activeRules = await GetRulesAsync(ct).ConfigureAwait(false);
        var nowUtc = DateTime.UtcNow;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        var sessionAllocated = await conn.ExecuteScalarAsync<long>(
            "SELECT COALESCE(total_allocated_bytes, 0) FROM scan_sessions WHERE id = @scanSessionId;",
            new { scanSessionId }).ConfigureAwait(false);

        // Fetch significant directories & files via ix_file_entries_allocated.
        var dirRows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            """
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanSessionId AND is_directory = 1 AND allocated_size >= @minBytes
            ORDER BY allocated_size DESC
            LIMIT @limit;
            """,
            new { scanSessionId, minBytes = DefaultMinCandidateBytes, limit = MaxCandidateDirectories }).ConfigureAwait(false);

        var fileRows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            """
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanSessionId AND is_directory = 0 AND allocated_size >= @minBytes
            ORDER BY allocated_size DESC
            LIMIT @limit;
            """,
            new { scanSessionId, minBytes = DefaultMinCandidateBytes, limit = MaxCandidateFiles }).ConfigureAwait(false);

        var siblingRows = await conn.QueryAsync<SiblingRow>(
            """
            SELECT parent_entry_id, lower(name) AS lower_name
            FROM file_entries
            WHERE scan_session_id = @scanSessionId AND is_directory = 1
              AND parent_entry_id IS NOT NULL
              AND lower(name) IN ('bin', 'obj');
            """,
            new { scanSessionId }).ConfigureAwait(false);

        var buildSiblings = new HashSet<(long ParentEntryId, string LowerName)>();
        foreach (var s in siblingRows)
        {
            buildSiblings.Add((s.ParentEntryId, s.LowerName));
        }

        var safeItems = new List<ClassifiedItemView>();
        var reviewItems = new List<ClassifiedItemView>();
        var protectedItems = new List<ClassifiedItemView>();
        var unknownItems = new List<ClassifiedItemView>();

        var denom = Math.Max(1.0, sessionAllocated);

        void ProcessEntry(ScanSessionMapper.FileEntryRow row)
        {
            var entry = ScanSessionMapper.ToEntryView(row);
            var result = _engine.Classify(new ClassificationContext(entry, buildSiblings, nowUtc), activeRules);
            var view = new ClassifiedItemView(
                entry.EntryId,
                entry.ParentEntryId,
                entry.FullPath,
                entry.Name,
                entry.Extension,
                entry.IsDirectory,
                entry.LogicalSize,
                entry.AllocatedSize,
                entry.FileCount,
                entry.ModifiedUtc,
                result.Category,
                result.Confidence,
                result.ConfidenceLevel,
                result.RuleId,
                result.RuleName,
                result.Reason,
                result.Consequences,
                result.RecommendedAction,
                result.SuggestedCommand,
                result.CanDeleteDirectly,
                result.IsStaleBuild,
                result.DaysSinceModified,
                entry.AllocatedSize * 100.0 / denom);

            switch (result.Category)
            {
                case DeletabilityCategory.SafeToDelete:
                    safeItems.Add(view);
                    break;
                case DeletabilityCategory.ReviewBeforeDeleting:
                    reviewItems.Add(view);
                    break;
                case DeletabilityCategory.Protected:
                    protectedItems.Add(view);
                    break;
                default:
                    if (entry.ParentEntryId.HasValue)
                    {
                        unknownItems.Add(view);
                    }
                    break;
            }
        }

        foreach (var row in dirRows)
        {
            ct.ThrowIfCancellationRequested();
            ProcessEntry(row);
        }

        foreach (var row in fileRows)
        {
            ct.ThrowIfCancellationRequested();
            ProcessEntry(row);
        }

        var dedupSafe = ClassificationEngine.DeduplicateNestedMatches(safeItems);
        var dedupReview = ClassificationEngine.DeduplicateNestedMatches(reviewItems);
        var dedupProtected = ClassificationEngine.DeduplicateNestedMatches(protectedItems);

        // Keep Safe/Review items disjoint so recoverable total never double-counts a child inside a Safe parent.
        var safePaths = dedupSafe.Select(i => PathUtil.Normalize(i.FullPath)).ToList();
        var cleanReview = dedupReview
            .Where(r =>
            {
                var p = PathUtil.Normalize(r.FullPath);
                return !safePaths.Any(sp => IsSameOrUnderPath(p, sp));
            })
            .ToList();

        var dedupUnknown = ClassificationEngine.DeduplicateNestedMatches(unknownItems)
            .Take(MaxStoredUnknownItems)
            .ToList();

        var allToPersist = new List<ClassifiedItemView>(dedupSafe.Count + cleanReview.Count + dedupProtected.Count + dedupUnknown.Count);
        allToPersist.AddRange(dedupSafe);
        allToPersist.AddRange(cleanReview);
        allToPersist.AddRange(dedupProtected);
        allToPersist.AddRange(dedupUnknown);

        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var delCmd = conn.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM scan_classifications WHERE scan_session_id = @scanId;";
            delCmd.Parameters.AddWithValue("@scanId", scanSessionId);
            await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO scan_classifications (
                    scan_session_id, entry_id, parent_entry_id, full_path, name, extension,
                    is_directory, logical_size, allocated_size, file_count, modified_at,
                    classification, confidence, rule_id, rule_name, reason, consequences,
                    recommended_action, suggested_command, can_delete_directly, is_stale_build,
                    days_since_modified, classified_at
                ) VALUES (
                    @scanId, @entryId, @parentId, @fullPath, @name, @ext,
                    @isDir, @logical, @allocated, @fileCount, @modifiedAt,
                    @classification, @confidence, @ruleId, @ruleName, @reason, @consequences,
                    @recommendedAction, @suggestedCommand, @canDelete, @isStale,
                    @daysSince, @classifiedAt
                );
                """;

            var pScanId = insertCmd.Parameters.Add("@scanId", SqliteType.Integer);
            var pEntryId = insertCmd.Parameters.Add("@entryId", SqliteType.Integer);
            var pParentId = insertCmd.Parameters.Add("@parentId", SqliteType.Integer);
            var pFullPath = insertCmd.Parameters.Add("@fullPath", SqliteType.Text);
            var pName = insertCmd.Parameters.Add("@name", SqliteType.Text);
            var pExt = insertCmd.Parameters.Add("@ext", SqliteType.Text);
            var pIsDir = insertCmd.Parameters.Add("@isDir", SqliteType.Integer);
            var pLogical = insertCmd.Parameters.Add("@logical", SqliteType.Integer);
            var pAllocated = insertCmd.Parameters.Add("@allocated", SqliteType.Integer);
            var pFileCount = insertCmd.Parameters.Add("@fileCount", SqliteType.Integer);
            var pModified = insertCmd.Parameters.Add("@modifiedAt", SqliteType.Integer);
            var pClass = insertCmd.Parameters.Add("@classification", SqliteType.Integer);
            var pConf = insertCmd.Parameters.Add("@confidence", SqliteType.Real);
            var pRuleId = insertCmd.Parameters.Add("@ruleId", SqliteType.Text);
            var pRuleName = insertCmd.Parameters.Add("@ruleName", SqliteType.Text);
            var pReason = insertCmd.Parameters.Add("@reason", SqliteType.Text);
            var pConseq = insertCmd.Parameters.Add("@consequences", SqliteType.Text);
            var pAction = insertCmd.Parameters.Add("@recommendedAction", SqliteType.Text);
            var pCmd = insertCmd.Parameters.Add("@suggestedCommand", SqliteType.Text);
            var pCanDelete = insertCmd.Parameters.Add("@canDelete", SqliteType.Integer);
            var pStale = insertCmd.Parameters.Add("@isStale", SqliteType.Integer);
            var pDays = insertCmd.Parameters.Add("@daysSince", SqliteType.Integer);
            var pClassifiedAt = insertCmd.Parameters.Add("@classifiedAt", SqliteType.Integer);

            pScanId.Value = scanSessionId;
            pClassifiedAt.Value = nowMs;

            await using var updateEntryCmd = conn.CreateCommand();
            updateEntryCmd.Transaction = tx;
            updateEntryCmd.CommandText = """
                UPDATE file_entries
                SET classification = @classification, confidence = @confidence
                WHERE scan_session_id = @scanId AND entry_id = @entryId;
                """;
            var uScanId = updateEntryCmd.Parameters.Add("@scanId", SqliteType.Integer);
            var uEntryId = updateEntryCmd.Parameters.Add("@entryId", SqliteType.Integer);
            var uClass = updateEntryCmd.Parameters.Add("@classification", SqliteType.Integer);
            var uConf = updateEntryCmd.Parameters.Add("@confidence", SqliteType.Real);
            uScanId.Value = scanSessionId;

            foreach (var item in allToPersist)
            {
                pEntryId.Value = item.EntryId;
                pParentId.Value = item.ParentEntryId.HasValue ? item.ParentEntryId.Value : DBNull.Value;
                pFullPath.Value = item.FullPath;
                pName.Value = item.Name;
                pExt.Value = item.Extension is null ? DBNull.Value : item.Extension;
                pIsDir.Value = item.IsDirectory ? 1 : 0;
                pLogical.Value = item.LogicalSize;
                pAllocated.Value = item.AllocatedSize;
                pFileCount.Value = item.FileCount;
                pModified.Value = item.ModifiedUtc.HasValue
                    ? new DateTimeOffset(DateTime.SpecifyKind(item.ModifiedUtc.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
                    : DBNull.Value;
                pClass.Value = (int)item.Classification;
                pConf.Value = item.Confidence;
                pRuleId.Value = item.RuleId;
                pRuleName.Value = item.RuleName;
                pReason.Value = item.Reason;
                pConseq.Value = item.Consequences;
                pAction.Value = item.RecommendedAction;
                pCmd.Value = item.SuggestedCommand is null ? DBNull.Value : item.SuggestedCommand;
                pCanDelete.Value = item.CanDeleteDirectly ? 1 : 0;
                pStale.Value = item.IsStaleBuild ? 1 : 0;
                pDays.Value = item.DaysSinceModified.HasValue ? item.DaysSinceModified.Value : DBNull.Value;
                await insertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                uEntryId.Value = item.EntryId;
                uClass.Value = (int)item.Classification;
                uConf.Value = item.Confidence;
                await updateEntryCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);

        var summary = new ClassificationSummary(
            scanSessionId,
            dedupSafe.Sum(i => i.AllocatedSize), dedupSafe.Count,
            cleanReview.Sum(i => i.AllocatedSize), cleanReview.Count,
            dedupProtected.Sum(i => i.AllocatedSize), dedupProtected.Count,
            dedupUnknown.Sum(i => i.AllocatedSize), dedupUnknown.Count,
            dedupSafe.Concat(cleanReview).Where(i => i.IsStaleBuild).Sum(i => i.AllocatedSize),
            dedupSafe.Concat(cleanReview).Count(i => i.IsStaleBuild),
            nowUtc);

        _logger.LogInformation(
            "Classified scan {ScanId}: Safe={SafeCount} ({SafeBytes}B), Review={ReviewCount} ({ReviewBytes}B), Protected={ProtectedCount}, Stale={StaleCount}",
            scanSessionId, summary.SafeCount, summary.SafeBytes, summary.ReviewCount, summary.ReviewBytes, summary.ProtectedCount, summary.StaleBuildCount);

        return summary;
    }

    public async Task<IReadOnlyList<ClassifiedItemView>> QueryItemsAsync(ClassificationQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var conditions = new List<string> { "c.scan_session_id = @scanId" };
        if (query.Category.HasValue)
        {
            conditions.Add("c.classification = @category");
        }

        if (query.StaleBuildsOnly)
        {
            conditions.Add("c.is_stale_build = 1");
        }

        string? like = null;
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            like = $"%{query.SearchText.Trim()}%";
            conditions.Add("(c.name LIKE @like OR c.full_path LIKE @like OR c.rule_name LIKE @like OR c.reason LIKE @like)");
        }

        var where = string.Join(" AND ", conditions);
        var limit = Math.Clamp(query.Limit, 1, 1000);
        var offset = Math.Max(0, query.Offset);

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ClassifiedRow>(
            $"""
            SELECT c.*, COALESCE(s.total_allocated_bytes, 1) AS session_allocated
            FROM scan_classifications c
            JOIN scan_sessions s ON s.id = c.scan_session_id
            WHERE {where}
            ORDER BY c.allocated_size DESC, c.entry_id ASC
            LIMIT @limit OFFSET @offset;
            """,
            new
            {
                scanId = query.ScanSessionId,
                category = query.Category.HasValue ? (int?)query.Category.Value : null,
                like,
                limit,
                offset
            }).ConfigureAwait(false);

        return rows.Select(r => new ClassifiedItemView(
            r.EntryId,
            r.ParentEntryId,
            r.FullPath,
            r.Name,
            r.Extension,
            r.IsDirectory != 0,
            r.LogicalSize,
            r.AllocatedSize,
            r.FileCount,
            r.ModifiedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(r.ModifiedAt.Value).UtcDateTime : null,
            (DeletabilityCategory)r.Classification,
            r.Confidence,
            ClassificationEngine.ToConfidenceLevel(r.Confidence),
            r.RuleId,
            r.RuleName,
            r.Reason,
            r.Consequences,
            r.RecommendedAction,
            r.SuggestedCommand,
            r.CanDeleteDirectly != 0,
            r.IsStaleBuild != 0,
            r.DaysSinceModified,
            r.AllocatedSize * 100.0 / Math.Max(1.0, r.SessionAllocated))).ToList();
    }

    private async Task EnsureBuiltInRulesSeededAsync(CancellationToken ct)
    {
        if (_builtInSeeded)
        {
            return;
        }

        await _seedLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_builtInSeeded)
            {
                return;
            }

            await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            foreach (var r in _engine.GetBuiltInRuleDefinitions())
            {
                await conn.ExecuteAsync(
                    """
                    INSERT OR IGNORE INTO classification_rules (
                        rule_id, name, description, category, pattern_kind, pattern,
                        required_parent_path, min_age_days, applies_to_dirs, applies_to_files,
                        can_delete_directly, confidence, reason, consequences, recommended_action,
                        suggested_command, is_built_in, is_enabled, priority
                    ) VALUES (
                        @RuleId, @Name, @Description, @Category, @PatternKind, @Pattern,
                        @RequiredParentPath, @MinAgeDays, @AppliesToDirs, @AppliesToFiles,
                        @CanDeleteDirectly, @Confidence, @Reason, @Consequences, @RecommendedAction,
                        @SuggestedCommand, 1, @IsEnabled, @Priority
                    );
                    """,
                    new
                    {
                        r.RuleId,
                        r.Name,
                        r.Description,
                        Category = (int)r.Category,
                        PatternKind = (int)r.PatternKind,
                        r.Pattern,
                        RequiredParentPath = r.RequiredParentPathContains,
                        r.MinAgeDays,
                        AppliesToDirs = r.AppliesToDirectories ? 1 : 0,
                        AppliesToFiles = r.AppliesToFiles ? 1 : 0,
                        CanDeleteDirectly = r.CanDeleteDirectly ? 1 : 0,
                        r.Confidence,
                        r.Reason,
                        r.Consequences,
                        r.RecommendedAction,
                        r.SuggestedCommand,
                        IsEnabled = r.IsEnabled ? 1 : 0,
                        r.Priority
                    }, tx).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            _builtInSeeded = true;
        }
        finally
        {
            _seedLock.Release();
        }
    }

    private static bool IsSameOrUnderPath(string path, string ancestor)
    {
        if (path.Equals(ancestor, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = ancestor.EndsWith('\\') ? ancestor : ancestor + "\\";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static ClassificationRuleDefinition ToRuleDefinition(RuleRow r) => new(
        r.RuleId,
        r.Name,
        r.Description,
        (DeletabilityCategory)r.Category,
        (ClassificationPatternKind)r.PatternKind,
        r.Pattern,
        r.RequiredParentPath,
        r.MinAgeDays,
        r.AppliesToDirs != 0,
        r.AppliesToFiles != 0,
        r.CanDeleteDirectly != 0,
        r.Confidence,
        r.Reason,
        r.Consequences,
        r.RecommendedAction,
        r.SuggestedCommand,
        r.IsBuiltIn != 0,
        r.IsEnabled != 0,
        r.Priority);

    private sealed class RuleRow
    {
        public string RuleId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public int Category { get; set; }
        public int PatternKind { get; set; }
        public string Pattern { get; set; } = string.Empty;
        public string? RequiredParentPath { get; set; }
        public int? MinAgeDays { get; set; }
        public int AppliesToDirs { get; set; }
        public int AppliesToFiles { get; set; }
        public int CanDeleteDirectly { get; set; }
        public double Confidence { get; set; }
        public string Reason { get; set; } = string.Empty;
        public string Consequences { get; set; } = string.Empty;
        public string RecommendedAction { get; set; } = string.Empty;
        public string? SuggestedCommand { get; set; }
        public int IsBuiltIn { get; set; }
        public int IsEnabled { get; set; }
        public int Priority { get; set; }
    }

    private sealed class ClassifiedRow
    {
        public long ScanSessionId { get; set; }
        public long EntryId { get; set; }
        public long? ParentEntryId { get; set; }
        public string FullPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Extension { get; set; }
        public int IsDirectory { get; set; }
        public long LogicalSize { get; set; }
        public long AllocatedSize { get; set; }
        public long FileCount { get; set; }
        public long? ModifiedAt { get; set; }
        public int Classification { get; set; }
        public double Confidence { get; set; }
        public string RuleId { get; set; } = string.Empty;
        public string RuleName { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string Consequences { get; set; } = string.Empty;
        public string RecommendedAction { get; set; } = string.Empty;
        public string? SuggestedCommand { get; set; }
        public int CanDeleteDirectly { get; set; }
        public int IsStaleBuild { get; set; }
        public int? DaysSinceModified { get; set; }
        public long SessionAllocated { get; set; }
    }

    private sealed class SummaryBucketRow
    {
        public int Classification { get; set; }
        public long ItemCount { get; set; }
        public long TotalBytes { get; set; }
        public long StaleCount { get; set; }
        public long StaleBytes { get; set; }
        public long? ClassifiedAt { get; set; }
    }

    private sealed class SiblingRow
    {
        public long ParentEntryId { get; set; }
        public string LowerName { get; set; } = string.Empty;
    }
}
