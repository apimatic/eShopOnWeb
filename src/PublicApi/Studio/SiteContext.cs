using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Slowly changing facts about the studio (time zone, locations, session types, referral types, required client
/// fields). Cached for a few hours so a process that runs for weeks still sees changes.
/// </summary>
public sealed class SiteContext
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly IMemoryCache _cache;

    public SiteContext(MindbodyPublicApiClient client, MindbodyGateway gateway, IMemoryCache cache)
    {
        _client = client;
        _gateway = gateway;
        _cache = cache;
    }

    private async Task<T> Cached<T>(string key, Func<Task<T>> load)
    {
        var value = await _cache.GetOrCreateAsync("studio:" + key, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            return load();
        });
        return value!;
    }

    public Task<TimeZoneInfo> TimeZone(CancellationToken ct) => Cached("tz", async () =>
    {
        var response = await _gateway.Call((site, token, c) => _client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = token, RequestSiteIds = [int.Parse(site)] },
            // This operation's request record has no SiteId member; the provider wants the header.
            new RequestOptions { Headers = [new HeaderParam("SiteId", site)] }, c), ct);
        var id = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(503, "The studio's time zone is not available right now.", true);
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
            throw new StudioException(503, "The studio's time zone is not available right now.", true);
        }
    });

    public Task<IReadOnlyList<Location>> Locations(CancellationToken ct) => Cached<IReadOnlyList<Location>>("locations", async () =>
    {
        var (items, _, _) = await Paging.Walk<Location>(async offset =>
        {
            var r = await _gateway.Call((site, token, c) => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = site, Authorization = token, RequestLimit = Paging.PageSize, RequestOffset = offset }, cancellationToken: c), ct);
            return (r.Locations ?? [], r.PaginationResponse?.TotalResults);
        }, 20);
        return items;
    });

    public Task<IReadOnlyList<SessionType>> SessionTypes(CancellationToken ct) => Cached<IReadOnlyList<SessionType>>("sessiontypes", async () =>
    {
        var (items, _, _) = await Paging.Walk<SessionType>(async offset =>
        {
            var r = await _gateway.Call((site, token, c) => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = site, Authorization = token, RequestLimit = Paging.PageSize, RequestOffset = offset }, cancellationToken: c), ct);
            return (r.SessionTypes ?? [], r.PaginationResponse?.TotalResults);
        }, 20);
        return items;
    });

    public Task<IReadOnlyList<string>> ReferralTypes(CancellationToken ct) => Cached<IReadOnlyList<string>>("referrals", async () =>
    {
        var r = await _gateway.Call((site, token, c) => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = site, Authorization = token }, cancellationToken: c), ct);
        return r.ReferralTypes ?? [];
    });

    public Task<IReadOnlyList<string>> RequiredClientFields(CancellationToken ct) => Cached<IReadOnlyList<string>>("requiredfields", async () =>
    {
        var r = await _gateway.Call((site, token, c) => _client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = site, Authorization = token }, cancellationToken: c), ct);
        return r.RequiredClientFields ?? [];
    });
}

/// <summary>Walks an offset-paged list with a cap that does not depend on the provider's cooperation.</summary>
public static class Paging
{
    public const int PageSize = 100;

    /// <returns>items, whether the cap stopped the walk before the provider's total, and the provider's total.</returns>
    public static async Task<(List<T> Items, bool Truncated, int? Total)> Walk<T>(
        Func<int, Task<(IReadOnlyList<T> Items, int? Total)>> fetch, int maxPages)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, t) = await fetch(page * PageSize);
            total = t ?? total;
            all.AddRange(items);
            if (items.Count < PageSize || (total.HasValue && (page + 1) * PageSize >= total.Value))
                return (all, false, total);
        }
        return (all, true, total);
    }
}
