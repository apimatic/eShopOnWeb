using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Mindbody returns wall-clock times for the studio without an offset. This helper attaches the
/// studio's own time zone so every value that leaves the API is an ISO-8601 instant with an offset.
/// </summary>
public static class StudioTime
{
    public static DateTimeOffset At(TimeZoneInfo zone, DateTime wallClock)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }

    public static DateTimeOffset FromProvider(TimeZoneInfo zone, DateTimeOffset providerValue)
    {
        return At(zone, providerValue.DateTime);
    }

    public static DateTimeOffset AtDate(TimeZoneInfo zone, DateOnly date, TimeOnly time)
    {
        return At(zone, date.ToDateTime(time));
    }

    public static DateOnly Today(TimeZoneInfo zone)
    {
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone));
    }

    public static DateTimeOffset ParseInstant(TimeZoneInfo zone, string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new StudioApiException(400, $"{field} is required.");
        }

        var timePart = value.Contains('T') ? value[(value.IndexOf('T') + 1)..] : string.Empty;
        var hasOffset = timePart.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
                        timePart.Contains('+') || timePart.Contains('-');

        if (hasOffset)
        {
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
            {
                throw new StudioApiException(400, $"{field} must be an ISO-8601 date-time.");
            }

            var inZone = TimeZoneInfo.ConvertTime(parsed, zone);
            return At(zone, inZone.DateTime);
        }

        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var wallClock))
        {
            throw new StudioApiException(400, $"{field} must be an ISO-8601 date-time.");
        }

        return At(zone, wallClock);
    }

    public static TimeOnly ParseProviderTime(string value)
    {
        if (TimeOnly.TryParseExact(value, new[] { "HH:mm:ss", "HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return time;
        }

        if (TimeOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
        {
            return time;
        }

        throw new StudioApiException(502, $"Mindbody returned an unreadable session time '{value}'.");
    }
}
