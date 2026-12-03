using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Mindbody reports class and availability times as wall-clock time at the studio (no offset). This resolves the
/// studio's time zone and re-expresses those times, and "today", at the studio's UTC offset for that date.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public SiteClock(MindbodyGateway gateway)
    {
        _gateway = gateway;
    }

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _loadedAt < Ttl)
        {
            return _zone;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _loadedAt < Ttl)
            {
                return _zone;
            }

            try
            {
                var siteId = int.Parse(_gateway.SiteId, CultureInfo.InvariantCulture);
                var response = await _gateway.CallAsync("GetSites", (c, token, t) => c.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    Authorization = token,
                    RequestSiteIds = [siteId],
                    // this operation's request record has no SiteId member: the site goes in as a header
                }, requestOptions: new RequestOptions { Headers = [new HeaderParam("siteId", _gateway.SiteId)] }, cancellationToken: t), ct);

                var id = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
                if (string.IsNullOrWhiteSpace(id))
                {
                    throw new StudioException(424, "The studio's time zone is not available.");
                }

                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _loadedAt = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or FormatException)
            {
                if (_zone is null)
                {
                    throw new StudioException(424, "The studio's time zone is not available.", ex);
                }
            }
            catch (StudioException) when (_zone is not null)
            {
                // keep serving with the last known zone; a studio's zone practically never changes
            }

            return _zone!;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
    }

    /// <summary>Interprets a wall-clock value as studio local time and returns it with the studio's offset for that date.</summary>
    public static DateTimeOffset FromSiteLocal(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
        {
            wall = wall.AddHours(1);
        }

        TimeSpan offset;
        if (zone.IsAmbiguousTime(wall))
        {
            // the earlier of the two instants carries the larger offset
            var offsets = zone.GetAmbiguousTimeOffsets(wall);
            offset = offsets[0] > offsets[1] ? offsets[0] : offsets[1];
        }
        else
        {
            offset = zone.GetUtcOffset(wall);
        }

        return new DateTimeOffset(wall, offset);
    }

    /// <summary>Takes a time as read by the SDK from an offset-less Mindbody value (the wall clock is the studio's).</summary>
    public static DateTimeOffset FromWire(DateTimeOffset wire, TimeZoneInfo zone) => FromSiteLocal(wire.DateTime, zone);

    /// <summary>Re-expresses an instant at the studio's offset.</summary>
    public static DateTimeOffset ToSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>
    /// A studio-local time sent in a request BODY (appointment start, date of birth). Observed against the sandbox:
    /// Mindbody takes a body date-time carrying a numeric offset as the UTC value read as studio wall-clock time, so the
    /// studio wall clock goes out with a zero offset to arrive unchanged.
    /// </summary>
    public static DateTimeOffset WallClockBody(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>
    /// A date sent to Mindbody as a query filter: midnight at the studio on that date. Mindbody converts an instant to studio
    /// time, so a UTC midnight would select the previous day.
    /// </summary>
    public static DateTimeOffset DateParam(DateOnly d, TimeZoneInfo zone) => FromSiteLocal(d.ToDateTime(TimeOnly.MinValue), zone);
}
