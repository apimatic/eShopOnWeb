using System;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The only place that touches offsets. Mindbody sends class and availability times as the
/// studio's local wall clock with no offset (the SDK stamps them +00:00), so the wall clock is
/// read from the parsed value and the studio's own zone is attached to it.
/// </summary>
public static class StudioTime
{
    public static TimeZoneInfo FindZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(503, "site_timezone_unknown", "The studio's time zone is unknown.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception) { /* try the other id flavour */ }
        try
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && win != null) return TimeZoneInfo.FindSystemTimeZoneById(win);
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana != null) return TimeZoneInfo.FindSystemTimeZoneById(iana);
        }
        catch (Exception) { }
        throw new StudioException(503, "site_timezone_unknown", "The studio's time zone is unknown.");
    }

    /// <summary>Attach the studio zone to a local wall clock, DST-aware. Null when the wall clock does not exist (spring-forward gap).</summary>
    public static DateTimeOffset? FromWallClock(DateTime wall, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) return null;
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    /// <summary>The wall clock of a value Mindbody sent (its offset is not meaningful), with the studio zone attached.</summary>
    public static DateTimeOffset? FromMindbody(DateTimeOffset? sent, TimeZoneInfo zone)
        => sent.HasValue ? (FromWallClock(sent.Value.DateTime, zone) ?? FromWallClock(sent.Value.DateTime.AddHours(1), zone)?.AddHours(-1)) : null;

    /// <summary>A caller's instant (any offset) as the studio's wall clock.</summary>
    public static DateTime ToWallClock(DateTimeOffset instant, TimeZoneInfo zone)
        => DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, zone).DateTime, DateTimeKind.Unspecified);

    /// <summary>A date for a Mindbody date filter (only the date part is compared).</summary>
    public static DateTimeOffset DateFilter(DateOnly date)
        => new(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    /// <summary>A wall clock as the value to send for a write (the SDK renders it as given, so the digits stay the studio's wall clock).</summary>
    public static DateTimeOffset WallClockForWire(DateTime wall)
        => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    public static DateOnly Today(TimeProvider time, TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);
}
