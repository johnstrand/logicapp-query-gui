using System.Globalization;

namespace LogicAppQueryGui.Services;

public static class DateInput
{
    static readonly string[] Formats =
    [
        "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss"
    ];

    /// <summary>
    /// Parses a local date/time typed by the user. Empty input yields null. A date-only end value is treated as
    /// the end of that day so the whole day is included, matching the CLI's <c>--end</c> behaviour.
    /// Values with an explicit offset/zone (ISO 8601) are honoured as-is.
    /// </summary>
    public static bool TryParse(string? text, bool isEnd, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        text = text.Trim();
        if (DateTime.TryParseExact(text, Formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
        {
            if (isEnd && text.Length == 10)
                local = local.Date.AddDays(1).AddTicks(-1);
            value = new DateTimeOffset(local);
            return true;
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }
}
