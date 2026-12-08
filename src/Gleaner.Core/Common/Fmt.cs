using System.Globalization;

namespace Gleaner.Core.Common;

/// <summary>Display formatting helpers (sizes, speeds, ages, durations). Invariant culture.</summary>
public static class Fmt
{
    private static readonly string[] Units = { "KB", "MB", "GB", "TB", "PB" };

    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        double v = bytes;
        int i = -1;
        do
        {
            v /= 1024;
            i++;
        } while (v >= 1024 && i < Units.Length - 1);
        string fmt = v < 10 ? "0.00" : v < 100 ? "0.0" : "0";
        return v.ToString(fmt, CultureInfo.InvariantCulture) + " " + Units[i];
    }

    public static string Speed(double bytesPerSecond) => Bytes((long)Math.Max(0, bytesPerSecond)) + "/s";

    /// <summary>Compact age: "45m", "7h", "12d", "3y".</summary>
    public static string Age(DateTime utc, DateTime nowUtc)
    {
        if (utc == default) return "";
        var d = nowUtc - utc;
        if (d.TotalDays >= 730) return Math.Max(2, (int)(d.TotalDays / 365.25)).ToString(CultureInfo.InvariantCulture) + "y";
        if (d.TotalDays >= 1) return ((int)d.TotalDays).ToString(CultureInfo.InvariantCulture) + "d";
        if (d.TotalHours >= 1) return ((int)d.TotalHours).ToString(CultureInfo.InvariantCulture) + "h";
        return Math.Max(0, (int)d.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m";
    }

    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
        return $"{t.Minutes}:{t.Seconds:00}";
    }

    public static string Count(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Local date/time for list columns.</summary>
    public static string Date(DateTime utc) =>
        utc == default ? "" : utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
