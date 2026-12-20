using System.Globalization;
using System.IO;

namespace PrintFlow.Workflow.Prn;

public static class ExternalPrnName
{
    public static string Preview(string folder, string? customName, DateOnly date, IEnumerable<string> reserved)
    {
        try { return Resolve(folder, customName, date, reserved); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        { return ex.Message; }
    }

    public static string Resolve(string folder, string? customName, DateOnly date, IEnumerable<string> reserved)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var paths = reserved.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Taken(string path) => paths.Contains(path) || File.Exists(path) || Directory.Exists(path);
        if (!string.IsNullOrWhiteSpace(customName))
        {
            var stem = customName.EndsWith(".prn", StringComparison.OrdinalIgnoreCase) ? customName[..^4] : customName;
            string device = stem.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem.Length is 0 or > 236 || stem.EndsWith('.') || stem.Trim() != stem ||
                stem.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                device is "CON" or "NUL" or "PRN" or "AUX" ||
                (device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) ||
                    device.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(device[3])))
                throw new ArgumentException("请输入有效的 PRN 文件名，不要包含目录。");
            var target = Path.Combine(folder, stem + ".prn");
            if (Taken(target)) throw new IOException("该文件名已存在或已被作业保留，请修改名称。");
            return target;
        }

        var prefix = Path.Combine(folder, date.ToString("ddMMyyyy", CultureInfo.InvariantCulture) + "#");
        long next = 1;
        foreach (var path in paths)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith(".prn", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(path.AsSpan(prefix.Length, path.Length - prefix.Length - 4),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= next && number < long.MaxValue)
                next = number + 1;
        }
        while (true)
        {
            string target = prefix + next.ToString(CultureInfo.InvariantCulture) + ".prn";
            if (!Taken(target)) return target;
            next = checked(next + 1);
        }
    }
}
