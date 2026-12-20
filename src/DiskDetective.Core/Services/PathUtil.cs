namespace DiskDetective.Core.Services;

public static class PathUtil
{
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(path.Trim());
        }
        catch
        {
            normalized = path.Trim().Replace('/', '\\');
        }

        if (normalized.Length == 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            return char.ToUpperInvariant(normalized[0]) + @":\";
        }

        if (normalized.Length >= 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\')
        {
            normalized = char.ToUpperInvariant(normalized[0]) + normalized[1..];
        }

        if (normalized.Length > 3)
        {
            normalized = normalized.TrimEnd('\\');
        }

        return normalized;
    }

    public static string GetDriveRoot(string path)
    {
        var normalized = Normalize(path);
        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            return char.ToUpperInvariant(normalized[0]) + @":\";
        }

        return string.Empty;
    }

    public static bool IsSameOrUnder(string candidatePath, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(rootPath))
        {
            return false;
        }

        var candidate = Normalize(candidatePath);
        var root = Normalize(rootPath);

        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (root.EndsWith('\\'))
        {
            return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        return candidate.Length > root.Length
               && candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)
               && candidate[root.Length] == '\\';
    }

    public static string GetExtension(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext) || ext == ".")
        {
            return "(none)";
        }

        return ext.TrimStart('.').ToLowerInvariant();
    }

    public static long RoundUpToCluster(long length, long clusterSize)
    {
        if (length <= 0)
        {
            return 0;
        }

        if (clusterSize <= 0)
        {
            return length;
        }

        var remainder = length % clusterSize;
        return remainder == 0 ? length : length + (clusterSize - remainder);
    }

    public static string FormatBytes(long bytes)
    {
        var isNeg = bytes < 0;
        double val = bytes == long.MinValue ? long.MaxValue : Math.Abs(bytes);
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var i = 0;
        while (val >= 1024 && i < units.Length - 1)
        {
            val /= 1024;
            i++;
        }

        var text = i == 0 ? $"{val:0} {units[i]}" : $"{val:0.##} {units[i]}";
        return isNeg ? "-" + text : text;
    }
}
