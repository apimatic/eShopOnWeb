using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Result of walking a paged list: what was read and whether it is the whole list.</summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, bool IsComplete);

public static class Paging
{
    public const int MaxPages = 20;

    /// <summary>Walks a limit/offset list until TotalResults, our page cap or the budget (the token) stops it.</summary>
    public static async Task<PagedResult<T>> WalkAsync<T>(Func<int, CancellationToken, Task<(IReadOnlyList<T> Items, int Total)>> page, CancellationToken ct)
    {
        var all = new List<T>();
        var total = 0;
        for (var i = 0; i < MaxPages; i++)
        {
            var (items, t) = await page(all.Count, ct);
            total = t;
            all.AddRange(items);
            if (items.Count == 0 || all.Count >= total)
                return new PagedResult<T>(all, total, true);
        }
        return new PagedResult<T>(all, total, false);
    }
}

/// <summary>
/// What the app needs to know about the studio site: its time zone and the sets that bookings are
/// validated against (session types, locations, referral types). Cached briefly; never guessed.
/// </summary>
public sealed class StudioSiteContext
{
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan SetTtl = TimeSpan.FromMinutes(10);

    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (DateTimeOffset At, object Value)> _cache = new();

    public StudioSiteContext(MindbodyGateway gateway) => _gateway = gateway;

    public Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct) => CachedAsync("zone", ZoneTtl, async () =>
    {
        // GetSites has no SiteId member on its request record, but the studio still wants the header.
        var r = await _gateway.ReadAsync((tok, ro, c) => _gateway.Client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = tok, RequestSiteIds = int.TryParse(_gateway.SiteId, out var siteNumber) ? [siteNumber] : null },
            new MindbodyPublicApi.Core.RequestOptions { MaxRetries = ro.MaxRetries, Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _gateway.SiteId)] }, c), ct);
        var id = r.Sites?.FirstOrDefault(s => s.Id.ToString() == _gateway.SiteId)?.TimeZone ?? r.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(502, "The studio did not say which time zone it is in.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(502, "The studio's time zone is not one this app understands.", ex);
        }
    }, ct);

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) => CachedAsync("sessiontypes", SetTtl, async () =>
    {
        var r = await Paging.WalkAsync<SessionType>(async (offset, c) =>
        {
            var p = await _gateway.ReadAsync((tok, ro, cc) => _gateway.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = tok, RequestOnlineOnly = true, RequestOffset = offset }, ro, cc), c);
            return (p.SessionTypes ?? [], p.PaginationResponse?.TotalResults ?? 0);
        }, ct);
        return FailClosed(r);
    }, ct);

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) => CachedAsync("locations", SetTtl, async () =>
    {
        var r = await Paging.WalkAsync<Location>(async (offset, c) =>
        {
            var p = await _gateway.ReadAsync((tok, ro, cc) => _gateway.Client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = _gateway.SiteId, Authorization = tok, RequestOffset = offset }, ro, cc), c);
            return (p.Locations ?? [], p.PaginationResponse?.TotalResults ?? 0);
        }, ct);
        return FailClosed(r);
    }, ct);

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) => CachedAsync("referrals", SetTtl, async () =>
    {
        var r = await _gateway.ReadAsync((tok, ro, c) => _gateway.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = tok }, ro, c), ct);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
    }, ct);

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) => CachedAsync("required", SetTtl, async () =>
    {
        var r = await _gateway.ReadAsync((tok, ro, c) => _gateway.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gateway.SiteId, Authorization = tok }, ro, c), ct);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
    }, ct);

    /// <summary>The site's UTC offset for one instant (never cached: daylight saving moves it).</summary>
    public static DateTimeOffset AttachSiteOffset(DateTime wallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }

    /// <summary>Reads a time Mindbody reports in site time: the wall clock is the truth, the offset comes from the site zone.</summary>
    public static DateTimeOffset FromSiteTime(DateTimeOffset reported, TimeZoneInfo zone) => AttachSiteOffset(reported.DateTime, zone);

    private static IReadOnlyList<T> FailClosed<T>(PagedResult<T> r) =>
        r.IsComplete ? r.Items : throw new StudioException(503, "The studio's list is too long to verify the request against.");

    private async Task<T> CachedAsync<T>(string key, TimeSpan ttl, Func<Task<T>> load, CancellationToken ct) where T : notnull
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < ttl)
                return (T)hit.Value;
            var value = await load();
            _cache[key] = (DateTimeOffset.UtcNow, value);
            return value;
        }
        finally
        {
            _gate.Release();
        }
    }
}
