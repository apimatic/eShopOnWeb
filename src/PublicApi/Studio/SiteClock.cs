using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio site's time zone (from Mindbody's site record), cached and refreshed so a
/// process that runs for weeks follows a changed setting. Every time the app returns is a
/// date-time in the site's zone with its UTC offset.
/// </summary>
public sealed class SiteClock
{
    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public SiteClock(MindbodyGateway gateway)
    {
        _gateway = gateway;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var refresh = TimeSpan.FromHours(Math.Max(1, _gateway.Options.ZoneRefreshHours));
        if (_zone is not null && DateTimeOffset.UtcNow - _loadedAt < refresh) return _zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _loadedAt < refresh) return _zone;
            var siteId = int.Parse(_gateway.SiteId, System.Globalization.CultureInfo.InvariantCulture);
            // GetSites has no SiteId member, so a staff token (bound to the site) is refused as
            // "site does not match": the call is made with the API key alone.
            var response = await _gateway.ReadAnonymous("GetSites", (c, opts) => c.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
                {
                    RequestSiteIds = new[] { siteId },
                }, requestOptions: opts, cancellationToken: ct), ct);

            var id = response.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(502, "The studio's time zone is not known.");
            _zone = Resolve(id!);
            _loadedAt = DateTimeOffset.UtcNow;
            return _zone;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TimeZoneInfo Resolve(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(iana); }
                catch (Exception e2) when (e2 is TimeZoneNotFoundException or InvalidTimeZoneException) { }
            }
            throw new StudioException(502, "The studio's time zone could not be resolved.", e);
        }
    }

    /// <summary>Today's date at the studio.</summary>
    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
    }

    /// <summary>A true instant, expressed in the site's zone with the offset in force at that instant.</summary>
    public static DateTimeOffset FromInstant(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>
    /// A site wall-clock time (no meaningful offset) expressed with the site's real offset.
    /// Returns null for a time that does not exist (spring-forward gap).
    /// </summary>
    public static DateTimeOffset? FromWallClock(DateTime wallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified)) return null;
        var offset = zone.IsAmbiguousTime(unspecified) ? zone.BaseUtcOffset : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    /// <summary>
    /// Mindbody time values are read by the SDK; a value sent without an offset is taken as UTC,
    /// so the wall-clock digits are the digits as sent. This reads them back as a site wall clock.
    /// </summary>
    public static DateTime WallClockDigits(DateTimeOffset readByDsk) => readByDsk.DateTime;

    /// <summary>
    /// A day as a Mindbody date-range parameter. Mindbody turns the instant it receives into the studio's
    /// local date, so a day is sent as the instant its local midnight happens (the SDK writes it in UTC);
    /// midnight UTC would name the previous day in a zone behind UTC.
    /// </summary>
    public static DateTimeOffset StartOfDay(DateOnly date, TimeZoneInfo zone) =>
        FromWallClock(date.ToDateTime(TimeOnly.MinValue), zone) ?? FromWallClock(date.ToDateTime(new TimeOnly(1, 0)), zone)!.Value;

    /// <summary>A calendar date of birth as the SDK should send it: midnight UTC, stored by Mindbody as that date.</summary>
    public static DateTimeOffset CalendarDateOnWire(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
