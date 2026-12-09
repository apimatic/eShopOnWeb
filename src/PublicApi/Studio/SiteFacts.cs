using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Facts about the studio site that change rarely (time zone, locations, session types, referral types,
/// required client fields). Cached with a TTL so a long-running app picks up changes without a restart.
/// </summary>
public class SiteFacts
{
    public const int MaxPages = 20;
    public const int PageSize = 100;
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(10);

    private readonly MindbodyGateway _mb;
    private readonly IMemoryCache _cache;

    public SiteFacts(MindbodyGateway mb, IMemoryCache cache)
    {
        _mb = mb;
        _cache = cache;
    }

    /// <summary>Walk a paged Mindbody list. <c>partial</c> is true when the page cap stopped the walk early.</summary>
    public static async Task<(List<T> Items, int Total, bool Partial)> WalkAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch)
    {
        var all = new List<T>();
        var total = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, p) = await fetch(all.Count, PageSize);
            var got = items?.Count ?? 0;
            all.AddRange(items ?? []);
            total = p?.TotalResults ?? all.Count;
            if (got == 0 || all.Count >= total) return (all, total, false);
        }
        return (all, total, all.Count < total);
    }

    private async Task<T> CachedAsync<T>(string key, TimeSpan ttl, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, ttl);
        return value;
    }

    public Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct) => CachedAsync("studio:zone", ZoneTtl, async () =>
    {
        var response = await _mb.ReadAsync("GetSites", (token, c) => _mb.Client.SiteApi.GetSites(
            new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = [int.Parse(_mb.SiteId, System.Globalization.CultureInfo.InvariantCulture)],
            },
            // GetSites has no SiteId member on its request record, yet the API refuses the call without the header
            new MindbodyPublicApi.Core.RequestOptions
            {
                Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _mb.SiteId)],
            }, c), ct);
        var id = response.Sites?.FirstOrDefault()?.TimeZone;
        return ResolveZone(id) ?? throw new StudioException(503, "The studio time zone could not be determined.");
    });

    private static TimeZoneInfo? ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && win is not null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana is not null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return null;
    }

    public Task<List<Location>> GetLocationsAsync(CancellationToken ct) => CachedAsync("studio:locations", ListTtl, async () =>
    {
        var (items, _, partial) = await WalkAsync(async (offset, limit) =>
        {
            var r = await _mb.ReadAsync("GetLocations", (token, c) => _mb.Client.SiteApi.GetLocations(
                new GetLocationsOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: c), ct);
            return (r.Locations, r.PaginationResponse);
        });
        if (partial) throw new StudioException(503, "The studio locations could not be listed completely.");
        return items;
    });

    public Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct) => CachedAsync("studio:sessiontypes", ListTtl, async () =>
    {
        var (items, _, partial) = await WalkAsync(async (offset, limit) =>
        {
            var r = await _mb.ReadAsync("GetSessionTypes", (token, c) => _mb.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = token,
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: c), ct);
            return (r.SessionTypes, r.PaginationResponse);
        });
        if (partial) throw new StudioException(503, "The studio session types could not be listed completely.");
        return items;
    });

    public Task<List<string>> GetReferralTypesAsync(CancellationToken ct) => CachedAsync("studio:referrals", ListTtl, async () =>
    {
        var r = await _mb.ReadAsync("GetClientReferralTypes", (token, c) => _mb.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _mb.SiteId, Authorization = token }, cancellationToken: c), ct);
        return (r.ReferralTypes ?? []).ToList();
    });

    public Task<List<string>> GetRequiredFieldsAsync(CancellationToken ct) => CachedAsync("studio:required", ListTtl, async () =>
    {
        var r = await _mb.ReadAsync("GetRequiredClientFields", (token, c) => _mb.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _mb.SiteId, Authorization = token }, cancellationToken: c), ct);
        return (r.RequiredClientFields ?? []).ToList();
    });
}
