using System;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Converts between Mindbody's site-local wall-clock times and ISO-8601 date-times with an offset.
/// Mindbody sends site-local times with no offset; the SDK model parses those with the machine's own zone, so the
/// only machine-independent reading of a parsed value is its wall clock (<c>DateTime</c>), never its instant.
/// </summary>
public sealed class StudioTime
{
    public TimeZoneInfo Zone { get; }

    public StudioTime(TimeZoneInfo zone) => Zone = zone;

    /// <summary>The site's wall clock behind a time the SDK parsed.</summary>
    public static DateTime Wall(DateTimeOffset parsed) => DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);

    /// <summary>Site-local "now".</summary>
    public DateTime NowWall(DateTimeOffset utcNow) => TimeZoneInfo.ConvertTime(utcNow, Zone).DateTime;

    /// <summary>
    /// Anchors a wall-clock time in the site zone with its real offset. A time that does not exist
    /// (spring-forward gap) yields null; an ambiguous time (fall-back overlap) takes the earlier offset.
    /// </summary>
    public DateTimeOffset? Anchor(DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (Zone.IsInvalidTime(wall))
            return null;
        var offset = Zone.IsAmbiguousTime(wall)
            ? Zone.GetAmbiguousTimeOffsets(wall).Max()
            : Zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>Site wall clock of an instant the caller supplied (with its own offset).</summary>
    public DateTime ToWall(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone).DateTime;

    /// <summary>
    /// How a wall-clock value is written to Mindbody: the SDK can only emit UTC, so the wall clock is carried as-is.
    /// </summary>
    public static DateTimeOffset ToWire(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);
}
