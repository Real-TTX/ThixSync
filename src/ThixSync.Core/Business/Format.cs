using System.Globalization;

namespace ThixSync.Core.Business;

/// <summary>
/// Numbers, sizes, speeds and durations in the culture and language in force (German: "1.204", "3,2 GB", "48,2 MB/s", "2 Min. 10 Sek.";
/// English: "1,204", "3.2 GB", "48.2 MB/s", "2 min 10 sec"), the same in the app, the tray, the protocol and the CLI (which pins de-DE).
/// </summary>
public static class Format
{
    /// <summary>The number format of the culture in force.</summary>
    private static NumberFormatInfo Numbers => CultureInfo.CurrentCulture.NumberFormat;

    private static readonly string[] Units = ["KB", "MB", "GB", "TB", "PB", "EB"];

    /// <summary>A size: "0 Bytes", "1 Byte", "512 Bytes", "12,3 KB", "3,2 GB", "512 GB" (1 KB = 1024 Bytes).</summary>
    public static string Bytes(long bytes)
    {
        if (bytes < 0)
        {
            return "-" + Bytes(bytes == long.MinValue ? long.MaxValue : -bytes);
        }

        if (bytes < 1024)
        {
            return bytes == 1 ? "1 Byte" : $"{Count(bytes)} Bytes";
        }

        double value = bytes;
        var unit = -1;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        // 1023,96 KB would round to "1024 KB": show the next unit instead
        if (value >= 1023.95 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value.ToString(value < 100 ? "0.0" : "0", Numbers)} {Units[unit]}";
    }

    /// <summary>A speed: "48,2 MB/s", "512 Bytes/s".</summary>
    public static string Speed(double bytesPerSecond) =>
        double.IsFinite(bytesPerSecond) && bytesPerSecond > 0 ? $"{Bytes((long)Math.Round(bytesPerSecond))}/s" : "0 Bytes/s";

    /// <summary>A duration: "45 Sek.", "2 Min. 10 Sek.", "1 Std. 5 Min.", "2 Tage 3 Std." (English "45 sec", "2 min 10 sec", "1 h 5 min", "2 days 3 h").</summary>
    public static string Duration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        var seconds = (long)Math.Round(duration.TotalSeconds);
        if (seconds < 60)
        {
            return F("{0} Sek.", "{0} sec", seconds);
        }

        var minutes = seconds / 60;
        if (minutes < 60)
        {
            var restSeconds = seconds % 60;
            return restSeconds == 0 ? F("{0} Min.", "{0} min", minutes) : F("{0} Min. {1} Sek.", "{0} min {1} sec", minutes, restSeconds);
        }

        var hours = minutes / 60;
        if (hours < 24)
        {
            var restMinutes = minutes % 60;
            return restMinutes == 0 ? F("{0} Std.", "{0} h", hours) : F("{0} Std. {1} Min.", "{0} h {1} min", hours, restMinutes);
        }

        var days = hours / 24;
        var restHours = hours % 24;
        var dayText = days == 1 ? T("1 Tag", "1 day") : F("{0} Tage", "{0} days", Count(days));
        return restHours == 0 ? dayText : F("{0} {1} Std.", "{0} {1} h", dayText, restHours);
    }

    /// <summary>A count with thousands separators: "1.204" (English "1,204").</summary>
    public static string Count(long count) => count.ToString("#,0", Numbers);

    /// <summary>A rate with one decimal below 10 ("2,5"), whole numbers above ("310").</summary>
    public static string Rate(double perSecond) =>
        !double.IsFinite(perSecond) || perSecond <= 0 ? "0" : perSecond < 10 ? perSecond.ToString("0.0", Numbers) : Count((long)Math.Round(perSecond));

    /// <summary>"1 Datei" / "12 Dateien" (English "1 file" / "12 files").</summary>
    public static string Files(long count) => count == 1 ? T("1 Datei", "1 file") : F("{0} Dateien", "{0} files", Count(count));
}
