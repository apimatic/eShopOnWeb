using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Facts about the studio site that rarely change (time zone, locations, session types, what a new client
/// must provide). The app runs for weeks, so every one is cached with a time limit and re-read afterwards:
/// a zone, a location or a referral source is never captured for the life of the process.
/// </summary>
public sealed class StudioSiteContext
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private const int PAGE_SIZE = 100;
    private const int MAX_PAGES = 50;

    private readonly MindbodyGateway _gateway;
    private readonly IMemoryCache _cache;

    public StudioSiteContext(MindbodyGateway gateway, IMemoryCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    private async Task<T> Cached<T>(string key, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null)
            return hit;
        var value = await load();
        _cache.Set(key, value, Ttl);
        return value;
    }

    public Task<TimeZoneInfo> GetZoneAsync(MindbodyGateway.Budget budget) => Cached("studio:zone", async () =>
    {
        // GetSites carries no SiteId member: the site is named with a header, and the staff token goes in as usual.
        var response = await _gateway.ReadAsync(budget, (auth, options, ct) => _gateway.Client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = auth },
            new RequestOptions
            {
                Timeout = options.Timeout,
                MaxRetries = options.MaxRetries,
                Headers = [new HeaderParam("siteId", _gateway.SiteId)],
            }, ct));
        var id = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw StudioException.Unavailable("The studio did not report its time zone.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw StudioException.Unavailable("The studio's time zone is not recognised by this server.", ex);
        }
    });

    public Task<IReadOnlyList<Location>> GetLocationsAsync(MindbodyGateway.Budget budget) => Cached<IReadOnlyList<Location>>("studio:locations", async () =>
        await Walk<Location>(async offset =>
        {
            var r = await _gateway.ReadAsync(budget, (auth, o, ct) => _gateway.Client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = _gateway.SiteId, Authorization = auth, RequestLimit = PAGE_SIZE, RequestOffset = offset }, o, ct));
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }));

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(MindbodyGateway.Budget budget) => Cached<IReadOnlyList<SessionType>>("studio:sessiontypes", async () =>
        await Walk<SessionType>(async offset =>
        {
            var r = await _gateway.ReadAsync(budget, (auth, o, ct) => _gateway.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = auth, RequestOnlineOnly = true, RequestLimit = PAGE_SIZE, RequestOffset = offset }, o, ct));
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }));

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(MindbodyGateway.Budget budget) => Cached<IReadOnlyList<string>>("studio:referrals", async () =>
    {
        var r = await _gateway.ReadAsync(budget, (auth, o, ct) => _gateway.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = auth }, o, ct));
        return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
    });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(MindbodyGateway.Budget budget) => Cached<IReadOnlyList<string>>("studio:requiredfields", async () =>
    {
        var r = await _gateway.ReadAsync(budget, (auth, o, ct) => _gateway.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gateway.SiteId, Authorization = auth }, o, ct));
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
    });

    /// <summary>Names of client indexes that must be assigned when a client is created by staff.</summary>
    public Task<IReadOnlyList<string>> GetRequiredIndexNamesAsync(MindbodyGateway.Budget budget) => Cached<IReadOnlyList<string>>("studio:requiredindexes", async () =>
    {
        var r = await _gateway.ReadAsync(budget, (auth, o, ct) => _gateway.Client.ClientApi.GetClientIndexes(
            new GetClientIndexesOperationRequest { SiteId = _gateway.SiteId, Authorization = auth, RequestRequiredOnly = true }, o, ct));
        return (IReadOnlyList<string>)(r.ClientIndexes ?? []).Where(i => i.RequiredBusinessMode == true)
            .Select(i => i.Name ?? i.Id?.ToString() ?? "index").ToList();
    });

    public const int PageSize = PAGE_SIZE;

    /// <summary>Walks every page; a runaway list is refused loudly instead of being cut short silently.</summary>
    public static async Task<IReadOnlyList<T>> Walk<T>(Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> page)
    {
        var all = new List<T>();
        for (var i = 0; i < MAX_PAGES; i++)
        {
            var (items, total) = await page(all.Count);
            if (items is null || items.Count == 0)
                return all;
            all.AddRange(items);
            if (total is not null && all.Count >= total)
                return all;
            if (total is null && items.Count < PAGE_SIZE)
                return all;
        }
        throw StudioException.Unavailable("The studio list is too large to read completely right now.");
    }
}
