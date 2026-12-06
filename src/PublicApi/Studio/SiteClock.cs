using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone (read from the site, refreshed hourly) and conversions between instants and the
/// site's wall clock. Offsets are computed per instant so daylight saving is always right.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan Refresh = TimeSpan.FromHours(1);
    private readonly StudioGateway _gateway;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(StudioGateway gateway, TimeProvider time)
    {
        _gateway = gateway;
        _time = time;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_zone != null && _time.GetUtcNow() - _loaded < Refresh) return _zone;
        await _gate.WaitAsync(ct);
        try
        {
            if (_zone != null && _time.GetUtcNow() - _loaded < Refresh) return _zone;
            try
            {
                var response = await _gateway.PublicAsync((o, c) => _gateway.Client.SiteApi.GetSites(
                    new GetSitesOperationRequest { RequestSiteIds = [int.Parse(_gateway.SiteId, CultureInfo.InvariantCulture)] }, o, c), ct);
                var tz = response.Sites?.FirstOrDefault()?.TimeZone;
                if (string.IsNullOrWhiteSpace(tz))
                    throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's time zone is not available.");
                _zone = Find(tz);
                _loaded = _time.GetUtcNow();
            }
            catch (StudioException) when (_zone != null)
            {
                // keep serving the previous zone; try again on the next call
            }
            return _zone ?? throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's time zone is not available.");
        }
        finally { _gate.Release(); }
    }

    private static TimeZoneInfo Find(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException)
        {
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana)) return TimeZoneInfo.FindSystemTimeZoneById(iana);
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win)) return TimeZoneInfo.FindSystemTimeZoneById(win);
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's time zone is not recognised.");
        }
    }

    /// <summary>The instant expressed with the site's own offset at that instant.</summary>
    public static DateTimeOffset InSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>Reads a clock time as site wall time (the clock reading in <paramref name="wall"/> is kept, its tag ignored).</summary>
    public static DateTimeOffset FromSiteWall(DateTime wall, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);
        var offset = zone.IsAmbiguousTime(unspecified) ? zone.GetAmbiguousTimeOffsets(unspecified).Max() : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    public static string Iso(DateTimeOffset instant, TimeZoneInfo zone)
        => InSite(instant, zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
