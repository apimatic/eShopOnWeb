using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's own time zone (read from Mindbody, refreshed daily). Mindbody's class and availability times are
/// site-local wall-clock times with no offset, so every time returned to the app gets the offset the site zone
/// has on that date. Never the server's zone, never UTC by default.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(24);

    private readonly MindbodyApi _api;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public SiteClock(MindbodyApi api, TimeProvider time)
    {
        _api = api;
        _time = time;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone is not null && _time.GetUtcNow() - _loadedAt < RefreshEvery)
        {
            return zone;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _loadedAt < RefreshEvery)
            {
                return _zone;
            }

            try
            {
                // GetSites has no SiteId header, so a site-bound staff token is refused (401): it is called without one.
                // Asking for this one site id returns its full details, time zone included.
                var response = await _api.ReadAsync((_, c) => _api.Client.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    RequestSiteIds = [_api.SiteIdNumber],
                }, new RequestOptions { Headers = [new HeaderParam("Authorization", null)] }, c), ct);

                var id = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
                if (string.IsNullOrWhiteSpace(id))
                {
                    throw new StudioException(503, "The studio's time zone is not available.");
                }

                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _loadedAt = _time.GetUtcNow();
                return _zone;
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(503, "The studio's time zone could not be resolved.", ex);
            }
            catch (StudioException) when (_zone is not null)
            {
                // Keep serving the last known zone rather than failing every request over a refresh problem.
                return _zone;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    /// <summary>A site-local wall-clock time (the kind of the value is ignored) with the site zone's offset on that date.</summary>
    public static DateTimeOffset FromWallClock(DateTime wall, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        // A time that does not exist (spring-forward gap) moves to the first instant after the gap;
        // an ambiguous time (fall-back overlap) takes its first (daylight) occurrence.
        if (zone.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddHours(1);
        }

        var offset = zone.IsAmbiguousTime(unspecified)
            ? zone.GetAmbiguousTimeOffsets(unspecified)[^1]
            : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    /// <summary>
    /// A site-local wall-clock time in the form Mindbody's request parsing reads as that wall clock. Mindbody converts a
    /// numeric offset to UTC and then reads the result as site-local time, so a value carrying the site's own offset
    /// (-08:00) lands hours away from where it was meant; a value written with a +00:00 offset keeps its wall clock.
    /// </summary>
    public static DateTimeOffset AsRequestWallClock(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>Re-expresses an instant in the site zone (the zone's offset at that instant).</summary>
    public static DateTimeOffset InZone(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);
}
