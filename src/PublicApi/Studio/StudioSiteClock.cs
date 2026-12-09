using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The site's time zone (from Mindbody) and the conversion of Mindbody's site-local wall-clock times into
/// ISO-8601 date-times with their UTC offset. Refreshed periodically so a long-running process follows changes.
/// </summary>
public sealed class StudioSiteClock
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly StudioStaffTokenProvider _tokens;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public StudioSiteClock(MindbodyPublicApiClient client, MindbodySettings settings, StudioStaffTokenProvider tokens)
    {
        _client = client;
        _settings = settings;
        _tokens = tokens;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone != null && DateTimeOffset.UtcNow - _loadedAt < MaxAge)
            return _zone;
        await _gate.WaitAsync(ct);
        try
        {
            if (_zone != null && DateTimeOffset.UtcNow - _loadedAt < MaxAge)
                return _zone;
            try
            {
                var r = await _client.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    Authorization = await _tokens.GetAsync(ct),
                    RequestSiteIds = int.TryParse(_settings.SiteId, out var id) ? new[] { id } : null
                }, new RequestOptions { Headers = new[] { new HeaderParam("SiteId", _settings.SiteId) } }, ct);
                var tz = r.Sites?.FirstOrDefault(s => s.Id?.ToString() == _settings.SiteId)?.TimeZone
                         ?? r.Sites?.FirstOrDefault()?.TimeZone;
                if (string.IsNullOrWhiteSpace(tz))
                    throw new StudioException(502, "The studio did not say which time zone it is in.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
                _loadedAt = DateTimeOffset.UtcNow;
                return _zone;
            }
            catch (Exception ex) when (_zone != null && ex is not OperationCanceledException)
            {
                // keep serving the last known zone if a refresh fails
                return _zone;
            }
            catch (TimeZoneNotFoundException ex)
            {
                throw new StudioException(502, "The studio's time zone is not known to this server.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Today's date at the studio.</summary>
    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
    }

    /// <summary>
    /// Mindbody sends site-local wall-clock times without an offset; the SDK labels them UTC but keeps the
    /// clock digits. Re-attach the site's real offset for that wall-clock time.
    /// </summary>
    public static DateTimeOffset FromWallClock(DateTime wall, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
            unspecified = unspecified.AddHours(1);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }

    public static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz");
}
