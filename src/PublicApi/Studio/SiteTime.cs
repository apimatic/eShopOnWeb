using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio's time zone, used to turn "a day + a time of day" into an instant with the right UTC offset.</summary>
public sealed class SiteTime
{
    private readonly TimeZoneInfo _zone;

    public SiteTime(TimeZoneInfo zone) => _zone = zone;

    public TimeSpan OffsetAt(DateTimeOffset instant) => _zone.GetUtcOffset(instant);

    /// <summary>
    /// Mindbody returns class, visit, appointment and availability times as studio wall-clock time with NO offset.
    /// The SDK parses such a value with the offset of whatever machine runs it, so only its date and time of day are
    /// meaningful: this puts them in the studio zone to get the real instant.
    /// </summary>
    public DateTimeOffset FromWall(DateTimeOffset parsed)
    {
        var wall = parsed.DateTime;
        if (TryLocal(DateOnly.FromDateTime(wall), TimeOnly.FromDateTime(wall), out var r)) return r;
        return new DateTimeOffset(wall.AddHours(1), _zone.GetUtcOffset(wall.AddHours(1)));   // inside a DST gap
    }

    public DateOnly Today(DateTimeOffset utcNow) => DateOnly.FromDateTime(utcNow.ToOffset(OffsetAt(utcNow)).DateTime);

    /// <summary>The local calendar day an instant falls on.</summary>
    public DateOnly DayOf(DateTimeOffset instant) => DateOnly.FromDateTime(instant.ToOffset(OffsetAt(instant)).DateTime);

    /// <summary>Time of day of an instant in studio time.</summary>
    public TimeOnly TimeOf(DateTimeOffset instant) => TimeOnly.FromDateTime(instant.ToOffset(OffsetAt(instant)).DateTime);

    /// <summary>Start of the local day as an instant (first existing wall time of that day).</summary>
    public DateTimeOffset StartOfDay(DateOnly day) =>
        TryLocal(day, TimeOnly.MinValue, out var v) ? v
        : TryLocal(day, new TimeOnly(1, 0), out var w) ? w
        : new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), _zone.BaseUtcOffset);

    /// <summary>Resolves a local date+time to an instant; false if the wall time does not exist (DST gap).
    /// An ambiguous wall time (DST overlap) takes the earlier offset.</summary>
    public bool TryLocal(DateOnly day, TimeOnly time, out DateTimeOffset result)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        if (_zone.IsInvalidTime(local))
        {
            result = default;
            return false;
        }
        var offset = _zone.IsAmbiguousTime(local)
            ? System.Linq.Enumerable.Max(_zone.GetAmbiguousTimeOffsets(local))   // the earlier instant has the larger offset
            : _zone.GetUtcOffset(local);
        result = new DateTimeOffset(local, offset);
        return true;
    }
}

/// <summary>Learns the studio zone once from the site record (cached with a TTL, so a changed zone is picked up).</summary>
public sealed class SiteTimeProvider
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);
    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SiteTime? _cached;
    private DateTimeOffset _cachedAt;

    public SiteTimeProvider(MindbodyGateway gateway) => _gateway = gateway;

    public async Task<SiteTime> GetAsync(CancellationToken ct)
    {
        var now = _gateway.UtcNow;
        if (_cached is not null && now - _cachedAt < Ttl) return _cached;
        await _lock.WaitAsync(ct);
        try
        {
            now = _gateway.UtcNow;
            if (_cached is not null && now - _cachedAt < Ttl) return _cached;

            // the site record is public to the API key: no staff token is sent
            var sites = await _gateway.ReadAsync((token, c) => _gateway.Client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
                {
                    RequestSiteIds = int.TryParse(_gateway.SiteId, out var id) ? [id] : null,
                }, MindbodyGateway.NoAuthorization, c), ct, needsStaffToken: false);
            var tzId = sites.Sites?.Count > 0 ? sites.Sites[0].TimeZone : null;
            if (string.IsNullOrWhiteSpace(tzId) || !TimeZoneInfo.TryFindSystemTimeZoneById(tzId, out var zone))
                throw new StudioException(503, "The studio's time zone could not be determined.");
            _cached = new SiteTime(zone);
            _cachedAt = now;
            return _cached;
        }
        finally
        {
            _lock.Release();
        }
    }
}
