using System.Text.Json;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.Infrastructure.Settings;

public sealed class JsonSettingsService : ISettingsService
{
    public const long MinNonZeroThresholdBytes = 64L * 1024L;          // 64 KiB
    public const long MaxThresholdBytes = 1024L * 1024L * 1024L;        // 1 GiB

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lock = new();
    private AppSettings _current;

    public string SettingsPath { get; }

    public AppSettings Current
    {
        get
        {
            lock (_lock)
            {
                return _current.Clone();
            }
        }
    }

    public event EventHandler? Changed;

    public JsonSettingsService(string dataDirectory)
    {
        var dir = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(dir);
        SettingsPath = Path.Combine(dir, "settings.json");
        _current = LoadInternal();
    }

    public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = Normalize(settings.Clone());

        return Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var json = JsonSerializer.Serialize(normalized, JsonOptions);
            var temp = SettingsPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, SettingsPath, overwrite: true);

            lock (_lock)
            {
                _current = normalized;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }, ct);
    }

    private AppSettings LoadInternal()
    {
        if (!File.Exists(SettingsPath))
        {
            var defaults = new AppSettings();
            var json = JsonSerializer.Serialize(defaults, JsonOptions);
            File.WriteAllText(SettingsPath, json);
            return defaults;
        }

        try
        {
            var json = File.ReadAllText(SettingsPath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            return Normalize(loaded);
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static AppSettings Normalize(AppSettings s)
    {
        s.Theme = string.Equals(s.Theme, "Dark", StringComparison.OrdinalIgnoreCase) ? "Dark" : "Light";
        s.ExcludedPaths = (s.ExcludedPaths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(PathUtil.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (s.LargeFileThresholdBytes <= 0)
        {
            s.LargeFileThresholdBytes = 0;
        }
        else
        {
            s.LargeFileThresholdBytes = Math.Clamp(s.LargeFileThresholdBytes, MinNonZeroThresholdBytes, MaxThresholdBytes);
        }

        s.ScanParallelism = Math.Clamp(s.ScanParallelism, 0, 16);
        s.DetailedScansToKeepPerDrive = Math.Clamp(s.DetailedScansToKeepPerDrive, 1, 10);
        if (!Enum.IsDefined(s.HardLinkMode))
        {
            s.HardLinkMode = HardLinkMode.WindowsDirectoryOnly;
        }

        return s;
    }
}
