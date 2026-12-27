using System.Globalization;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Каква дата пази колоната. LocalMoment се показва в зоната на сървъра, а OffsetMoment пази отместването на всяка стойност.</summary>
internal enum DateKind { None, Date, Moment, LocalMoment, OffsetMoment }

/// <summary>Сменя датата в показаната стойност, без да губи часа, частите от секундата и часовата зона.</summary>
internal static partial class DateText
{
    private const string Midnight = "00:00:00";

    /// <summary>Day е null, когато няма стойност или тя не е дата, например 0000-00-00 в MySQL.</summary>
    public static (DateTime? Day, string Time) Read(string? text) =>
        Parts().Match(text ?? "") is { Success: true } match && !match.Groups["rest"].Value.EndsWith("BC", StringComparison.Ordinal) &&
        DateTime.TryParseExact(match.Groups["day"].Value, "yyyy-M-d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? (day, match.Groups["time"].Success ? match.Groups["time"].Value : Midnight) : (null, Midnight);

    /// <summary>Часът като 09:05:03, също когато е написан 9:05. Null, ако не е час.</summary>
    public static string? Time(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
            return Midnight;
        var dot = text.IndexOf('.');
        return Clock().IsMatch(text) && TimeOnly.TryParseExact(dot < 0 ? text : text[..dot], ["H:m", "H:m:s"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + (dot < 0 ? "" : text[dot..]) : null;
    }

    /// <param name="old">Досегашната стойност. От нея остават разделителят и зоната.</param>
    public static string Write(DateKind kind, string? old, DateTime day, string time)
    {
        var match = Read(old).Day is null ? Match.Empty : Parts().Match(old!);
        var (mark, rest) = (match.Groups["mark"].Value, match.Groups["rest"].Value);
        if (kind == DateKind.Date)
            return Day(day) + mark + match.Groups["time"].Value + rest;
        return Day(day) + (mark.Length == 0 ? " " : mark) + time + kind switch
        {
            // Отместването е друго през лятото. Без него сървърът пази показания час.
            DateKind.LocalMoment => "",
            // Без отместване сървърът би приел часа за UTC.
            DateKind.OffsetMoment when rest.Length == 0 => " " + Offset(day.Date + (TimeSpan.TryParse(time, CultureInfo.InvariantCulture, out var clock) ? clock : default)),
            _ => rest
        };
    }

    public static string Now(DateKind kind, string? old)
    {
        var now = DateTime.Now;
        if (kind == DateKind.Date)
            return Day(now);
        var match = Parts().Match(old ?? "");
        var mark = match.Groups["mark"].Value;
        return Day(now) + (mark.Length == 0 ? " " : mark) + now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + kind switch
        {
            DateKind.LocalMoment => Offset(now),
            DateKind.OffsetMoment => " " + Offset(now),
            _ => match.Groups["rest"].Length > 0 ? Offset(now) : ""
        };
    }

    private static string Day(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Offset(DateTime moment) =>
        new DateTimeOffset(DateTime.SpecifyKind(moment, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(moment)).ToString("zzz", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^\s*(?<day>\d{4}-\d{1,2}-\d{1,2})(?:(?<mark>[ T])(?<time>\d{1,2}:\d{2}(?::\d{2}(?:\.\d+)?)?)(?<rest>.*?))?\s*$")]
    private static partial Regex Parts();
    [GeneratedRegex(@"^\d{1,2}:\d{1,2}(:\d{1,2}(\.\d+)?)?$")]
    private static partial Regex Clock();
}
