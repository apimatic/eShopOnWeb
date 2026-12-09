using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Mindbody sends class and appointment date-times as site-local wall-clock strings with no offset; the SDK
/// labels such a string +00:00. This type puts the site's real offset back and renders ISO-8601 with it.
/// </summary>
public sealed class StudioTime
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:sszzz";

    public TimeZoneInfo Zone { get; }

    public StudioTime(TimeZoneInfo zone) => Zone = zone;

    /// <summary>The site's current local date-time.</summary>
    public DateTime LocalNow => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime;

    public DateOnly Today => DateOnly.FromDateTime(LocalNow);

    /// <summary>The wall-clock reading of an SDK date-time (the SDK stored the site-local wall time as UTC).</summary>
    public static DateTime Wall(DateTimeOffset sdkValue) => DateTime.SpecifyKind(sdkValue.UtcDateTime, DateTimeKind.Unspecified);

    public DateTimeOffset ToInstant(DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        TimeSpan offset;
        if (Zone.IsInvalidTime(wall))
            offset = Zone.BaseUtcOffset; // spring-forward gap: that wall time does not exist
        else if (Zone.IsAmbiguousTime(wall))
            offset = Zone.GetAmbiguousTimeOffsets(wall)[0] > Zone.GetAmbiguousTimeOffsets(wall)[1]
                ? Zone.GetAmbiguousTimeOffsets(wall)[0] : Zone.GetAmbiguousTimeOffsets(wall)[1]; // the earlier instant
        else
            offset = Zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public string Render(DateTime wall) => ToInstant(wall).ToString(Format, CultureInfo.InvariantCulture);

    public string Render(DateTimeOffset sdkValue) => Render(Wall(sdkValue));

    public string RenderInstant(DateTimeOffset instant) =>
        TimeZoneInfo.ConvertTime(instant, Zone).ToString(Format, CultureInfo.InvariantCulture);

    public bool IsGap(DateTime wall) => Zone.IsInvalidTime(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified));

    /// <summary>
    /// A bare date for Mindbody, which compares dates only: noon UTC, so the date is the same whether Mindbody
    /// reads it as UTC or converts it to the site's zone. (The SDK always sends date-times as UTC.)
    /// </summary>
    public static DateTimeOffset DateArg(DateOnly d) => new(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);
}
