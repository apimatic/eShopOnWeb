using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio's own clock. Mindbody schedules are in the site's time zone; every time the app returns
/// carries that zone's UTC offset for that very day (so daylight saving is right), and "today" is the site's today.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public SiteClock(MindbodyGateway gateway)
    {
        _gateway = gateway;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _gateway.Time.GetUtcNow() - _loadedAt < RefreshEvery) return _zone;
        await _lock.WaitAsync(ct);
        try
        {
            if (_zone is not null && _gateway.Time.GetUtcNow() - _loadedAt < RefreshEvery) return _zone;
            var siteIds = int.TryParse(_gateway.SiteId, out var siteNumber) ? new[] { siteNumber } : null;
            var sites = await _gateway.ReadAsync((token, options, c) => _gateway.Client.SiteApi.GetSites(
                new GetSitesOperationRequest { Authorization = token },
                // this operation has no siteId member: the studio is named by a header
                (options ?? new MindbodyPublicApi.Core.RequestOptions()) with { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", _gateway.SiteId)] }, c), ct);
            var name = sites.Sites?.FirstOrDefault(s => siteIds is null || s.Id == siteIds[0])?.TimeZone;
            if (string.IsNullOrWhiteSpace(name))
                throw new StudioException(System.Net.HttpStatusCode.FailedDependency, "The studio did not report its time zone.");
            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(System.Net.HttpStatusCode.FailedDependency, $"The studio's time zone '{name}' is not known to this server.", ex);
            }
            _loadedAt = _gateway.Time.GetUtcNow();
            return _zone;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_gateway.Time.GetUtcNow(), zone).DateTime);
    }

    /// <summary>A studio wall-clock time as an instant with the site's offset for that day.</summary>
    public static DateTimeOffset FromLocal(DateTime wallClock, TimeZoneInfo zone)
    {
        wallClock = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wallClock)) wallClock = wallClock.AddHours(1);   // skipped by a spring-forward
        var offset = zone.IsAmbiguousTime(wallClock)
            ? zone.GetAmbiguousTimeOffsets(wallClock).Max()
            : zone.GetUtcOffset(wallClock);
        return new DateTimeOffset(wallClock, offset);
    }

    /// <summary>
    /// A date-time read from Mindbody. Mindbody writes the studio's wall-clock time; whatever offset the
    /// SDK attached while parsing (the process's own, when the wire has none) is discarded and the
    /// site's offset for that day is used instead.
    /// </summary>
    public static DateTimeOffset FromWire(DateTimeOffset wire, TimeZoneInfo zone) => FromLocal(wire.DateTime, zone);
}
