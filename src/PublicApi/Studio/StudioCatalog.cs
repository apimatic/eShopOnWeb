using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio's local time: a zone from the site record, or the UTC offset Mindbody itself stamps on the site's times.</summary>
public sealed class SiteClock
{
    private readonly TimeZoneInfo? _zone;
    private readonly TimeSpan _fixedOffset;

    public SiteClock(TimeZoneInfo zone) { _zone = zone; }
    public SiteClock(TimeSpan fixedOffset) { _fixedOffset = fixedOffset; }

    public TimeSpan OffsetAt(DateTime localDateTime)
    {
        if (_zone is null) return _fixedOffset;
        var unspecified = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
        if (_zone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);
        return _zone.GetUtcOffset(unspecified);
    }

    /// <summary>A local date and time in the studio, as the instant it is, carrying the studio's offset.</summary>
    public DateTimeOffset At(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time);
        return new DateTimeOffset(local, OffsetAt(local));
    }

    /// <summary>
    /// A time Mindbody returned for a class, visit or appointment. Those are the studio's wall-clock time with no offset on the
    /// wire; the SDK stamps its own host's offset on them, so only the wall-clock part is meaningful.
    /// </summary>
    public DateTimeOffset FromWall(DateTimeOffset parsed)
    {
        var wall = DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, OffsetAt(wall));
    }

    public DateTimeOffset ToLocal(DateTimeOffset instant)
    {
        if (_zone is null) return instant.ToOffset(_fixedOffset);
        return TimeZoneInfo.ConvertTime(instant, _zone);
    }

    public DateOnly Today(DateTimeOffset now) => DateOnly.FromDateTime(ToLocal(now).DateTime);
}

/// <summary>Studio reference data, cached for a bounded time; a failed refresh keeps the stale copy for a day.</summary>
public class StudioCatalog
{
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(1);
    private static readonly TimeSpan Stale = TimeSpan.FromHours(24);

    private readonly MindbodyGateway _mb;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioCatalog> _logger;

    public StudioCatalog(MindbodyGateway mb, IMemoryCache cache, ILogger<StudioCatalog> logger)
    {
        _mb = mb;
        _cache = cache;
        _logger = logger;
    }

    private async Task<T> CachedAsync<T>(string key, Func<Task<T>> load) where T : class
    {
        if (_cache.TryGetValue<(T Value, DateTimeOffset At)>(key, out var hit) && DateTimeOffset.UtcNow - hit.At < Fresh)
            return hit.Value;
        try
        {
            var value = await load();
            _cache.Set(key, (value, DateTimeOffset.UtcNow), new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Stale, Size = null });
            return value;
        }
        catch (StudioException ex) when (hit.Value is not null)
        {
            _logger.LogWarning("Refreshing {Key} failed ({Message}); using the stale copy", key, ex.Message);
            return hit.Value;
        }
    }

    private static StudioException Truncated(string what) =>
        new MindbodyCallException(502, "mindbody_incomplete", $"The studio's {what} could not be read completely.", false, null);

    public Task<SiteClock> GetClockAsync(CancellationToken ct) => CachedAsync("studio:clock", async () =>
    {
        TimeSpan? fallback = null;
        // 1. the site record's time zone
        try
        {
            var sites = await _mb.ReadAsync(t => _mb.Client.SiteApi.GetSites(new GetSitesOperationRequest { Authorization = t }, cancellationToken: ct), ct, retryOnAuth: false);
            var id = sites.Sites?.FirstOrDefault()?.TimeZone;
            if (!string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
                return new SiteClock(zone);
        }
        catch (StudioException ex)
        {
            _logger.LogInformation("Site record unavailable ({Message}); taking the studio's offset from its schedule", ex.Message);
        }

        // 2. the offset Mindbody states on trainer availability. (Class times carry none: the SDK stamps the host's offset on them.)
        var types = await GetSessionTypesAsync(ct);
        foreach (var type in types.Where(t => string.Equals(t.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase) && t.Id is not null).Take(5))
        {
            var r = await _mb.ReadAsync(t => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestSessionTypeIds = [type.Id!.Value],
                RequestStartDate = DateTimeOffset.UtcNow.AddDays(1),   // sent with an offset, Mindbody answers with the studio's own
                RequestLimit = 1
            }, cancellationToken: ct), ct);
            var a = r.Availabilities?.FirstOrDefault(x => x.StartDateTime.HasValue)?.StartDateTime;
            if (a is null) continue;
            var hostOffset = TimeZoneInfo.Local.GetUtcOffset(a.Value.DateTime);
            // an offset equal to the host's may just be the SDK's stamp on a time that had none; look at another type first
            if (a.Value.Offset == hostOffset && type != types.Last()) { fallback ??= a.Value.Offset; continue; }
            return new SiteClock(a.Value.Offset);
        }
        if (fallback is { } f) return new SiteClock(f);
        throw new MindbodyCallException(502, "mindbody_timezone", "The studio's time zone could not be determined.", false, null);
    });

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) => CachedAsync("studio:sessiontypes", async () =>
    {
        var (items, complete) = await _mb.ReadAllAsync<SessionType>(async (t, limit, offset) =>
        {
            var r = await _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = _mb.SiteId, Authorization = t, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct);
        if (!complete) throw Truncated("session types");
        return (IReadOnlyList<SessionType>)items;
    });

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) => CachedAsync("studio:locations", async () =>
    {
        var (items, complete) = await _mb.ReadAllAsync<Location>(async (t, limit, offset) =>
        {
            var r = await _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = _mb.SiteId, Authorization = t, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.Locations, r.PaginationResponse);
        }, ct);
        if (!complete) throw Truncated("locations");
        return (IReadOnlyList<Location>)items;
    });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) => CachedAsync("studio:referrals", async () =>
    {
        var r = await _mb.ReadAsync(t => _mb.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        { SiteId = _mb.SiteId, Authorization = t }, cancellationToken: ct), ct);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? new List<string>());
    });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) => CachedAsync("studio:requiredfields", async () =>
    {
        var r = await _mb.ReadAsync(t => _mb.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        { SiteId = _mb.SiteId, Authorization = t }, cancellationToken: ct), ct);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? new List<string>());
    });

    /// <summary>The studio's start times of day for a session type (the full set; not paged).</summary>
    public Task<IReadOnlyList<TimeOnly>> GetSessionGridAsync(int sessionTypeId, CancellationToken ct) => CachedAsync($"studio:grid:{sessionTypeId}", async () =>
    {
        var r = await _mb.ReadAsync(t => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        { SiteId = _mb.SiteId, Authorization = t, RequestSessionTypeIds = [sessionTypeId] }, cancellationToken: ct), ct);
        var strings = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        var times = new List<TimeOnly>();
        foreach (var s in strings ?? new List<string>())
        {
            if (TimeOnly.TryParse(s, out var t)) times.Add(t);
            else if (DateTime.TryParse(s, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
            else throw new MindbodyCallException(502, "mindbody_unreadable", "The studio's session times could not be understood.", false, null);
        }
        return (IReadOnlyList<TimeOnly>)times.Distinct().OrderBy(x => x).ToList();
    });
}
