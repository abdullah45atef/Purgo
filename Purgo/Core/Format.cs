using System.Globalization;

namespace Purgo.Core;

public static class Format
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };
    private static readonly string[] ArabicUnits = { "بايت", "كيلو", "ميجا", "جيجا", "تيرا" };

    public static string Size(long bytes)
    {
        var units = L.IsRtl ? ArabicUnits : Units;
        if (bytes <= 0) return "0 " + units[0];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        string number = unit == 0 || value >= 100
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture);
        return $"{number} {units[unit]}";
    }

    public static string Count(int n, string singular, string? plural = null) => L.Count(n, singular, plural);

    public static string Date(DateTime? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

    public static string DateTime(DateTime d) => d.ToString("yyyy-MM-dd  HH:mm", CultureInfo.InvariantCulture);
}
