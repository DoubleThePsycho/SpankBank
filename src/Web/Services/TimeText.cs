using System.Globalization;

namespace SpankBank.Web.Services;

/// <summary>The one way dates and times are written in the web UI: 05/12/2026 and 05/12/2026 04:33 (day first, 24-hour clock).</summary>
public static class TimeText
{
    public const string DateFormat = "dd/MM/yyyy";
    public const string DateTimeFormat = "dd/MM/yyyy HH:mm";

    public static string Day(DateTimeOffset at) => at.ToString(DateFormat, CultureInfo.InvariantCulture);
    public static string Day(DateTime at) => at.ToString(DateFormat, CultureInfo.InvariantCulture);
    public static string Moment(DateTimeOffset at) => at.ToString(DateTimeFormat, CultureInfo.InvariantCulture);
    public static string Moment(DateTime at) => at.ToString(DateTimeFormat, CultureInfo.InvariantCulture);

    /// <summary>A date from the ISO text the catalog keeps ("2026-12-03T13:12:30+00:00"); anything unreadable comes back as it was.</summary>
    public static string Day(string? iso)
        => DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? Day(at) : iso ?? "";
}
