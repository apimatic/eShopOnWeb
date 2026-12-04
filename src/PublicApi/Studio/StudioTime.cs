using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Remembers the studio's time zone (it practically never changes; re-read every few hours).</summary>
public sealed class StudioSiteCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _fetched;

    public TimeZoneInfo? Zone => _zone is not null && DateTimeOffset.UtcNow - _fetched < Ttl ? _zone : null;

    public void Set(TimeZoneInfo zone)
    {
        _zone = zone;
        _fetched = DateTimeOffset.UtcNow;
    }
}

/// <summary>
/// Mindbody returns class, availability and appointment times as the studio's local wall-clock time with no UTC
/// offset, and reads times we send the same way. Every time the API returns is re-expressed with the studio's real
/// UTC offset (DST aware) so the mobile app always gets ISO-8601 with an offset.
/// </summary>
public static class StudioTime
{
    /// <summary>
    /// The SDK parses an offset-less wire value against the host's local offset, so only the wall-clock part
    /// (<see cref="DateTimeOffset.DateTime"/>) is meaningful; it is re-attached to the studio's offset.
    /// </summary>
    public static DateTimeOffset FromWire(DateTimeOffset parsed, TimeZoneInfo zone) => FromWall(parsed.DateTime, zone);

    public static DateTimeOffset FromWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1); // a wall time skipped by the DST jump forward
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>The studio-local wall clock of an instant.</summary>
    public static DateTime ToWall(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, zone).DateTime, DateTimeKind.Unspecified);

    public static DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(ToWall(DateTimeOffset.UtcNow, zone));

    /// <summary>
    /// The SDK always writes a DateTimeOffset as a UTC instant ("...Z"), while Mindbody applies date filters to a date.
    /// Studio-local noon of the wanted day lands on that same calendar date whether Mindbody reads the UTC date or converts
    /// the instant to the studio's zone (midnight would fall on the previous day for one of the two readings).
    /// </summary>
    public static DateTimeOffset ForDateFilter(DateOnly date, TimeZoneInfo zone) =>
        FromWall(date.ToDateTime(new TimeOnly(12, 0)), zone);

    /// <summary>
    /// For times we WRITE (an appointment's start/end): the SDK serialises a DateTimeOffset as "...Z" but Mindbody reads the
    /// clock digits as studio-local time and ignores the zone (verified against the sandbox), so the studio wall clock is
    /// labelled as UTC. Sending the true UTC instant books the session hours off.
    /// </summary>
    public static DateTimeOffset ForWallClock(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    public static bool TryParseDate(string? text, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return true;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            date = DateOnly.FromDateTime(dto.DateTime); // the calendar date as written by the caller
            return true;
        }
        return false;
    }
}
