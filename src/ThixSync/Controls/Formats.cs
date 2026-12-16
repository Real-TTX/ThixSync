using System.Globalization;
using ThixSync.Core.Infrastructure;

namespace ThixSync.Controls;

/// <summary>
/// Numbers, sizes, speeds and times for every page in the culture in force (German on a German system: "3,2 GB", "48,2 MB/s", "1.204 Dateien",
/// "Heute, 10:24", "Gestern, 20:00"). Times are local and measured against <see cref="AppClock"/> (pinned in the snapshots).
/// </summary>
public static class Formats
{
    /// <summary>The culture of formatting in force (MatLanguage: the system's, or the chosen language with the region of the system).</summary>
    public static CultureInfo Culture => MatDesktop.MatLanguage.Culture;

    /// <summary>The culture in force (the old name; it was always de-DE): use <see cref="Culture"/>.</summary>
    public static CultureInfo German => Culture;

    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    /// <summary>"0 B", "512 B", "12,3 KB", "4,6 MB", "123 GB", "1,2 TB" (1 KB = 1024 B, as Explorer and Finder count).</summary>
    public static string Bytes(long bytes)
    {
        double value = Math.Abs(bytes);
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var sign = bytes < 0 ? "−" : "";
        if (unit == 0)
        {
            return $"{sign}{value:0} B";
        }

        return sign + value.ToString(value >= 100 ? "0" : "0.0", Culture) + " " + Units[unit];
    }

    /// <summary>"48,2 MB/s".</summary>
    public static string Speed(double bytesPerSecond) => Bytes((long)Math.Max(0, bytesPerSecond)) + "/s";

    /// <summary>"37 Dateien/s", "2,6 Dateien/s".</summary>
    public static string FileSpeed(double filesPerSecond) =>
        (filesPerSecond >= 10 ? filesPerSecond.ToString("0", Culture) : Math.Max(0, filesPerSecond).ToString("0.0", Culture)) + T(" Dateien/s", " files/s");

    /// <summary>"1.204" (German thousands).</summary>
    public static string Count(long count) => count.ToString("N0", Culture);

    /// <summary>"1 Datei", "1.204 Dateien".</summary>
    public static string Files(long count) => count == 1 ? T("1 Datei", "1 file") : F("{0} Dateien", "{0} files", Count(count));

    /// <summary>"41 %".</summary>
    public static string Percent(double fraction) => Math.Clamp(fraction * 100, 0, 100).ToString("0", Culture) + T(" %", "%");

    /// <summary>"45 s", "3 Min. 12 s", "1 Std. 4 Min.".</summary>
    public static string Duration(TimeSpan duration)
    {
        if (duration.TotalSeconds < 60)
        {
            return $"{Math.Max(0, Math.Round(duration.TotalSeconds)):0} s";
        }

        return duration.TotalMinutes < 60
            ? F("{0} Min. {1} s", "{0} min {1} s", (int)duration.TotalMinutes, duration.Seconds)
            : F("{0} Std. {1} Min.", "{0} h {1} min", (int)duration.TotalHours, duration.Minutes);
    }

    /// <summary>"noch 2 Min." / "noch 40 s" / "wird berechnet …".</summary>
    public static string Remaining(TimeSpan? remaining) => remaining is { } left
        ? left.TotalSeconds < 60 ? F("noch {0:0} s", "{0:0} s left", Math.Max(1, Math.Round(left.TotalSeconds))) : left.TotalMinutes < 60 ? F("noch {0:0} Min.", "{0:0} min left", Math.Ceiling(left.TotalMinutes)) : F("noch {0} Std. {1} Min.", "{0} h {1} min left", (int)left.TotalHours, left.Minutes)
        : T("wird berechnet …", "calculating …");

    /// <summary>"Heute, 10:24", "Gestern, 20:00", "Morgen, 20:00", "Mo., 16.11., 20:00" (this week), "12.11.2025, 09:14".</summary>
    public static string When(DateTimeOffset value)
    {
        var local = value.ToLocalTime();
        var today = AppClock.Today;
        var culture = Culture;
        var time = local.ToString("t", culture);
        var dayMonth = local.ToString(DayMonthPattern(culture), culture);
        var days = (local.Date - today).Days;
        return days switch
        {
            0 => F("Heute, {0}", "Today, {0}", time),
            -1 => F("Gestern, {0}", "Yesterday, {0}", time),
            1 => F("Morgen, {0}", "Tomorrow, {0}", time),
            > 1 and < 7 => F("{0}., {1}, {2}", "{0}, {1}, {2}", culture.DateTimeFormat.GetAbbreviatedDayName(local.DayOfWeek).TrimEnd('.'), dayMonth, time),
            _ => local.Year == today.Year ? $"{dayMonth}, {time}" : $"{local.ToString("d", culture)}, {time}",
        };
    }

    /// <summary>Day and month without the year: "dd.MM." in German, else the short date of the culture without its year ("M/d").</summary>
    private static string DayMonthPattern(CultureInfo culture)
    {
        if (IsGerman)
        {
            return "dd.MM.";
        }

        var pattern = culture.DateTimeFormat.ShortDatePattern;
        var start = pattern.IndexOf('y');
        if (start < 0)
        {
            return pattern;
        }

        var end = pattern.LastIndexOf('y') + 1;
        // the separator beside the year goes with it ("M/d/yyyy" → "M/d", "yyyy-MM-dd" → "MM-dd")
        if (end < pattern.Length)
        {
            end++;
        }
        else if (start > 0)
        {
            start--;
        }

        return pattern.Remove(start, end - start).Trim();
    }

    /// <summary><see cref="When"/> or "–".</summary>
    public static string When(DateTimeOffset? value) => value is { } moment ? When(moment) : "–";

    /// <summary>"vor 3 Min.", "vor 2 Std.", or <see cref="When"/> for anything older than a day.</summary>
    public static string Ago(DateTimeOffset value)
    {
        var age = AppClock.UtcNow - value.ToUniversalTime();
        if (age < TimeSpan.FromMinutes(1))
        {
            return T("gerade eben", "just now");
        }

        if (age < TimeSpan.FromHours(1))
        {
            return F("vor {0} Min.", "{0} min ago", (int)age.TotalMinutes);
        }

        return age < TimeSpan.FromHours(12) ? F("vor {0} Std.", "{0} h ago", (int)age.TotalHours) : When(value);
    }
}
