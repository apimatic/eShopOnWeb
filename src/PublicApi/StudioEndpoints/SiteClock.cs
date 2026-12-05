using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio's time zone (from GetSites, refreshed hourly) and the wall-clock/offset arithmetic built on it.</summary>
public class SiteClock
{
    private readonly StudioGateway _gateway;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(StudioGateway gateway, ILogger<SiteClock> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _loaded < TimeSpan.FromHours(1))
            return _zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _loaded < TimeSpan.FromHours(1))
                return _zone;

            // GetSites has no SiteId member on its request record; the site is named by the SiteId header.
            var response = await _gateway.StaffAsync((auth, token) => _gateway.Client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
                {
                    Authorization = auth,
                    RequestSiteIds = [int.Parse(_gateway.SiteId)],
                },
                new RequestOptions { Headers = [new HeaderParam("SiteId", _gateway.SiteId)] }, token), ct);

            var id = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id ?? throw new TimeZoneNotFoundException("no time zone reported"));
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError("Studio time zone '{Zone}' cannot be resolved", id);
                throw new StudioException(503, "The studio's time zone could not be determined.", ex);
            }
            _loaded = DateTimeOffset.UtcNow;
            return _zone;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Site-local wall clock as an instant with the site's real offset on that date.</summary>
    public static DateTimeOffset FromWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// Recovers the wall clock Mindbody printed (the SDK's own instant is unreliable, see OffsetCapture) and
    /// re-labels it with the site's real offset on that date.
    /// </summary>
    public static DateTimeOffset FromProvider(DateTimeOffset sdkValue, TimeSpan? rawLabel, TimeZoneInfo zone) =>
        FromWall(rawLabel is TimeSpan label ? sdkValue.ToOffset(label).DateTime : sdkValue.DateTime, zone);

    /// <summary>Today's calendar date at the site (midnight, unspecified kind).</summary>
    public static DateTime TodayAtSite(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;

    public static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz");
}
