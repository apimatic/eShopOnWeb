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

/// <summary>Studio reference data. Every entry expires, so changes at the studio show up without a restart.</summary>
public class StudioLookups
{
    private static readonly TimeSpan ShortLived = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SiteLived = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _mb;
    private readonly IMemoryCache _cache;

    public StudioLookups(MindbodyGateway mb, IMemoryCache cache)
    {
        _mb = mb;
        _cache = cache;
    }

    private async Task<T> Cached<T>(string key, TimeSpan ttl, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit != null) return hit;
        var value = await load();
        _cache.Set(key, value, ttl);
        return value;
    }

    private string K(string name) => $"studio:{_mb.SiteId}:{name}";

    public Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct) => Cached(K("zone"), SiteLived, async () =>
    {
        var siteId = int.Parse(_mb.SiteId);
        var resp = await _mb.ReadAsync((tok, o, c) => _mb.Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = tok,
            RequestSiteIds = [siteId],
        }, o, c), ct);
        var site = resp.Sites?.FirstOrDefault(s => s.Id == siteId) ?? resp.Sites?.FirstOrDefault();
        return StudioTime.FindZone(site?.TimeZone);
    });

    public Task<List<Location>> GetLocationsAsync(CancellationToken ct) => Cached(K("locations"), ShortLived, async () =>
    {
        var (items, _, truncated) = await _mb.PagedAsync<Location>(async (tok, limit, offset, c) =>
        {
            var r = await _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = _mb.SiteId, Authorization = tok, RequestLimit = limit, RequestOffset = offset }, cancellationToken: c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, 5, ct);
        if (truncated) throw new StudioException(503, "upstream_incomplete", "The studio's locations could not be read completely.");
        return items;
    });

    /// <summary>Session types the studio offers online (cached).</summary>
    public Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct) => Cached(K("sessiontypes"), ShortLived, async () =>
    {
        var (items, _, truncated) = await _mb.PagedAsync<SessionType>(async (tok, limit, offset, c) =>
        {
            var r = await _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = _mb.SiteId, Authorization = tok, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset }, cancellationToken: c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, 5, ct);
        if (truncated) throw new StudioException(503, "upstream_incomplete", "The studio's session types could not be read completely.");
        return items;
    });

    public Task<List<string>> GetReferralTypesAsync(CancellationToken ct) => Cached(K("referrals"), ShortLived, async () =>
    {
        var r = await _mb.ReadAsync((tok, o, c) => _mb.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        { SiteId = _mb.SiteId, Authorization = tok }, o, c), ct);
        return r.ReferralTypes?.ToList() ?? new List<string>();
    });

    public Task<List<string>> GetRequiredClientFieldsAsync(CancellationToken ct) => Cached(K("requiredfields"), ShortLived, async () =>
    {
        var r = await _mb.ReadAsync((tok, o, c) => _mb.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        { SiteId = _mb.SiteId, Authorization = tok }, o, c), ct);
        return r.RequiredClientFields?.ToList() ?? new List<string>();
    });
}
