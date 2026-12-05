using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio's time zone (from GetSites, cached with a TTL) and the conversions that need it.
/// Offsets are computed per instant, so a daylight-saving change during weeks of uptime is handled.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly StudioGateway _gateway;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(StudioGateway gateway, IOptions<MindbodySettings> settings, TimeProvider time)
    {
        _gateway = gateway;
        _settings = settings.Value;
        _time = time;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone is not null && _time.GetUtcNow() - _loaded < Ttl)
            return zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _loaded < Ttl)
                return _zone;
            try
            {
                var siteId = int.Parse(_settings.SiteId!, CultureInfo.InvariantCulture);
                var response = await _gateway.CallWithoutTokenAsync("GetSites", () => _gateway.Client.SiteApi.GetSites(
                    new GetSitesOperationRequest { RequestSiteIds = [siteId] },
                    // GetSites has no SiteId member and a staff token for another site id is refused, so the call goes out with the
                    // SiteId header and without the (empty by default, and malformed) Authorization header.
                    new RequestOptions { Headers = [new HeaderParam("SiteId", _settings.SiteId), new HeaderParam("Authorization", null)] },
                    ct));
                var id = response.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone;
                _zone = Resolve(id);
                _loaded = _time.GetUtcNow();
                return _zone;
            }
            catch (StudioException) when (_zone is not null)
            {
                return _zone; // keep serving the last known zone rather than failing every request
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TimeZoneInfo Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(503, "The studio's time zone is not available.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windowsId))
                return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
            throw new StudioException(503, "The studio's time zone is not available.", ex);
        }
    }

    /// <summary>The studio sends wall-clock times with no offset; the wall clock is what counts.</summary>
    public static DateTime Wall(DateTimeOffset parsed) => parsed.DateTime;

    /// <summary>Wall-clock time in the studio's zone → instant with the correct offset (DST gap: null; ambiguous: earlier).</summary>
    public static DateTimeOffset? FromWall(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            return null;
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public static DateTimeOffset ToZone(TimeZoneInfo zone, DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, zone);

    public DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    /// <summary>ISO-8601 with its UTC offset, never "Z"-less and never offset-less.</summary>
    public static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
