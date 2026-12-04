using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Everything about the studio's wall clock. Mindbody answers class and appointment times as site-local
/// date-times with no offset, and the SDK gives an offset-less string whatever offset the host happens to use
/// (the machine's own, or UTC), so only the wall-clock reading of the parsed value (<c>.DateTime</c>) is
/// reliable: it is the site-local time. That reading lives here and nowhere else.
/// </summary>
public sealed class StudioClock
{
    public TimeZoneInfo Zone { get; }

    public StudioClock(string timeZoneId)
    {
        Zone = Resolve(timeZoneId);
    }

    private static TimeZoneInfo Resolve(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows) && windows is not null)
                return TimeZoneInfo.FindSystemTimeZoneById(windows);
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana is not null)
                return TimeZoneInfo.FindSystemTimeZoneById(iana);
            throw new StudioException(503, "The studio time zone is unavailable.", ex);
        }
    }

    public DateOnly Today(DateTimeOffset now) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Zone).DateTime);

    /// <summary>A site-local wall-clock time as an instant carrying the site's UTC offset for that moment.</summary>
    public DateTimeOffset FromWall(DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (Zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = Zone.IsAmbiguousTime(wall)
            ? Zone.GetAmbiguousTimeOffsets(wall)[0]
            : Zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>A date-time read from a Mindbody site-local string, as an instant with the site offset.</summary>
    public DateTimeOffset? FromSiteLocal(DateTimeOffset? parsedAsUtc) =>
        parsedAsUtc is null ? null : FromWall(parsedAsUtc.Value.DateTime);

    /// <summary>The wall-clock time (site-local) of an instant.</summary>
    public DateTime ToWall(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone).DateTime;

    /// <summary>
    /// A value to send for a "date" request member. The SDK writes request instants in UTC and Mindbody then reads
    /// them in the site's time zone, so local noon keeps the intended calendar date.
    /// </summary>
    public DateTimeOffset DateParam(DateOnly date) => FromWall(date.ToDateTime(new TimeOnly(12, 0)));

    /// <summary>
    /// A site-local wall-clock time for a request BODY field. The SDK writes request instants as UTC (<c>...Z</c>) and
    /// Mindbody takes the clock reading of a body date-time as the site's local time (checked against the sandbox), so
    /// the wall-clock numbers go out as an offset-zero value.
    /// </summary>
    public static DateTimeOffset WallParam(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);
}
