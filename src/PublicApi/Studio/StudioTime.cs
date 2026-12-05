using System;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioTime
{
    /// <summary>
    /// Mindbody sends many times as site-local wall-clock time; whatever offset the deserialiser attached
    /// is the host's, so only the clock reading is kept and the site's own offset is applied.
    /// </summary>
    public static DateTimeOffset? FromWallClock(DateTimeOffset raw, TimeZoneInfo zone) => FromWall(raw.DateTime, zone);

    /// <summary>
    /// Attaches the site's offset to a wall-clock time. A time skipped by a clock change has no meaning (null);
    /// a repeated one takes the first (daylight) offset.
    /// </summary>
    public static DateTimeOffset? FromWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) return null;
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }
}
