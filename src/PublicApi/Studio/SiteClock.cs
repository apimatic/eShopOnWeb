using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Mindbody sends class and availability times as the studio's wall clock with no offset, and the SDK labels them
/// with whatever offset it assumes. Only the wall-clock part (<c>.DateTime</c>) is trusted; this turns it into a
/// date-time with the studio's real UTC offset (DST included) and back.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly StudioGateway _gateway;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(StudioGateway gateway, TimeProvider? time = null)
    {
        _gateway = gateway;
        _time = time ?? TimeProvider.System;
    }

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _loaded < Ttl) return _zone;
        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _loaded < Ttl) return _zone;
            try
            {
                var id = await _gateway.ReadAsync(async (token, _) =>
                {
                    var r = await _gateway.Client.SiteApi.GetSites(new GetSitesOperationRequest
                    {
                        Authorization = token,
                        RequestSiteIds = new[] { int.Parse(_gateway.SiteId) },
                    }, _gateway.WithSiteHeader(), ct);
                    return r.Sites?.FirstOrDefault()?.TimeZone;
                }, ct);
                if (string.IsNullOrWhiteSpace(id)) throw StudioException.Unavailable("The studio's time zone is not known.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _loaded = _time.GetUtcNow();
            }
            catch (Exception ex) when (_zone is not null && (ex is StudioException or TimeZoneNotFoundException or InvalidTimeZoneException))
            {
                // Keep serving the last known zone rather than failing every request over a refresh.
                _loaded = _time.GetUtcNow() - Ttl + TimeSpan.FromMinutes(5);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw StudioException.Unavailable("The studio's time zone is not recognised.", ex);
            }
            return _zone!;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The studio's wall clock now.</summary>
    public async Task<DateTime> NowAsync(CancellationToken ct) =>
        TimeZoneInfo.ConvertTime(_time.GetUtcNow(), await ZoneAsync(ct)).DateTime;

    /// <summary>Studio wall clock → instant with the studio's UTC offset. A wall time inside a DST gap is moved forward, or null when <paramref name="skipGap"/>.</summary>
    public static DateTimeOffset? Resolve(DateTime wall, TimeZoneInfo zone, bool skipGap = false)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
        {
            if (skipGap) return null;
            var before = zone.GetUtcOffset(wall.AddHours(-3));
            var utc = new DateTimeOffset(wall, before).ToUniversalTime();
            return TimeZoneInfo.ConvertTime(utc, zone);
        }
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>Provider value (wall clock labelled with some offset) → instant with the studio's real offset.</summary>
    public static DateTimeOffset FromProvider(DateTimeOffset providerValue, TimeZoneInfo zone) =>
        Resolve(providerValue.DateTime, zone)!.Value;

    /// <summary>Instant → studio wall clock.</summary>
    public static DateTime ToWall(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone).DateTime;

    /// <summary>The wall clock as the SDK writes it.</summary>
    public static DateTimeOffset ForProvider(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>
    /// A calendar date for a Mindbody date filter. The SDK writes an instant in UTC and Mindbody takes the studio-local
    /// date of that instant, so midnight UTC lands on the previous day for any studio west of UTC. Noon UTC is the same
    /// calendar date in every zone from UTC-12 to UTC+11.
    /// </summary>
    public static DateTimeOffset ForProviderDate(DateOnly date) => new(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
}
