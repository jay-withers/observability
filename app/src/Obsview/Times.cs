using System.Globalization;

namespace Obsview;

public static class Times
{
    /// <summary>A malformed string is null, so one bad row is skipped rather than a 500. No offset means UTC.</summary>
    public static DateTimeOffset? Parse(object? value) => value switch
    {
        DateTimeOffset at => at.ToUniversalTime(),
        DateTime at => new DateTimeOffset(DateTime.SpecifyKind(at, at.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : at.Kind)).ToUniversalTime(),
        string text => ParseText(text),
        _ => null,
    };

    private static DateTimeOffset? ParseText(string text)
    {
        var style = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, style, out var when) ? when : null;
    }

    public static DateOnly Day(DateTimeOffset when) => DateOnly.FromDateTime(when.UtcDateTime);

    public static DateTimeOffset Midnight(DateOnly day) =>
        new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>Milliseconds and <c>Z</c> only: anything else is outside ECMAScript's format and may be Invalid Date.</summary>
    public static string JsTime(DateTimeOffset when) =>
        when.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary><c>yyyy-MM-dd</c>, as a chart's category axis reads it.</summary>
    public static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string IsoStamp(DateTimeOffset when) =>
        when.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);

    /// <summary>"3 Nov": a day of the month with no leading zero, and the month's short name.</summary>
    public static string DayMonth(DateOnly day) => day.ToString("d MMM", CultureInfo.InvariantCulture);
}
