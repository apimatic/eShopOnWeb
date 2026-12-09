using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio's clock. Mindbody class and availability times are wall-clock times in the site's time zone with no offset,
/// so every instant we return is rebuilt from the site's zone (DST-correct). The zone is cached and refreshed on a TTL so a
/// long-running process follows changes; the last known good zone is kept when a refresh fails.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);
    private readonly MindbodyGateway _gateway;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public SiteClock(MindbodyGateway gateway, MindbodySettings settings, TimeProvider time, ILogger<SiteClock> logger)
    {
        _gateway = gateway;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_zone != null && now - _loadedAt < Ttl) return _zone;
        await _lock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (_zone != null && now - _loadedAt < Ttl) return _zone;
            try
            {
                var response = await _gateway.CallAsync((c, token, opts) => c.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    Authorization = token,
                    RequestSiteIds = new[] { int.Parse(_settings.SiteId) },
                }, opts with { Headers = [new HeaderParam("SiteId", _settings.SiteId)] }, ct), ct, write: false); // the GetSites request record has no SiteId member
                var tz = response.Sites is { Count: > 0 } ? response.Sites[0].TimeZone : null;
                if (string.IsNullOrWhiteSpace(tz)) throw StudioException.Unavailable("The studio did not report a time zone.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
                _loadedAt = now;
            }
            catch (Exception ex) when (_zone != null && ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Site time zone refresh failed; keeping last known zone {Zone}", _zone.Id);
                _loadedAt = now - Ttl + TimeSpan.FromMinutes(5); // look again in 5 minutes
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw StudioException.Unavailable("The studio's time zone is not recognised.", ex);
            }
            return _zone!;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Today's date at the studio.</summary>
    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    /// <summary>Interpret what the SDK parsed from an offset-less Mindbody value (its clock part) as studio-local time.</summary>
    public static DateTimeOffset FromWire(DateTimeOffset wire, TimeZoneInfo zone) =>
        FromSiteLocal(wire.DateTime, zone) ?? new DateTimeOffset(DateTime.SpecifyKind(wire.DateTime, DateTimeKind.Unspecified), zone.GetUtcOffset(wire.DateTime.AddHours(1)));

    /// <summary>Studio-local wall time to an instant; null for a time that does not exist (DST gap). Ambiguous times use the earlier offset.</summary>
    public static DateTimeOffset? FromSiteLocal(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) return null;
        TimeSpan offset;
        if (zone.IsAmbiguousTime(wall))
        {
            offset = TimeSpan.MinValue;
            foreach (var o in zone.GetAmbiguousTimeOffsets(wall)) if (o > offset) offset = o;
        }
        else
        {
            offset = zone.GetUtcOffset(wall);
        }
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>The instant expressed with the studio's UTC offset at that instant.</summary>
    public static DateTimeOffset ToSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>
    /// The studio wall-clock time with a zero offset, the form the add-appointment start time must take: sandbox testing showed that a
    /// start time carrying the real offset (e.g. -08:00) is shifted and refused as "staff not available".
    /// </summary>
    public static DateTimeOffset ForRequest(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>
    /// Midnight at the start of a studio day, with the studio's offset. Read filters must carry the real offset: sandbox testing showed
    /// that a zero-offset midnight is converted to the previous studio day and returns nothing.
    /// </summary>
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone) =>
        FromSiteLocal(day.ToDateTime(TimeOnly.MinValue), zone) ?? ForRequest(day.ToDateTime(TimeOnly.MinValue));
}
