using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Reads of what the studio offers: site time zone, locations, session types, referral types. Short-lived
/// in-memory cache (these are not claims). Every list is read to its last page.
/// </summary>
public class StudioReferenceData
{
    internal const int PageGuard = 50;
    private static readonly TimeSpan SiteTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly IMemoryCache _cache;
    private readonly string _siteId;

    public StudioReferenceData(MindbodyPublicApiClient client, MindbodyGateway gateway, IMemoryCache cache,
        IOptions<MindbodySettings> settings)
    {
        _client = client;
        _gateway = gateway;
        _cache = cache;
        _siteId = settings.Value.SiteId!;
    }

    public string SiteId => _siteId;

    public async Task<StudioTime> GetTimeAsync(CancellationToken ct)
    {
        var zone = await Cached("studio:tz", SiteTtl, async () =>
        {
            var wanted = int.TryParse(_siteId, out var id) ? new[] { id } : null;
            var response = await _gateway.StaffAsync("GetSites", (token, c) => _client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest { RequestSiteIds = wanted, Authorization = token },
                // GetSites has no siteId member: without the header the staff token is refused as belonging to another site.
                new MindbodyPublicApi.Core.RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", _siteId)] },
                cancellationToken: c), ct);
            var name = response.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(name))
                throw new StudioException(503, "The studio's time zone is not known.");
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(503, "The studio's time zone could not be resolved.", false, ex);
            }
        });
        return new StudioTime(zone);
    }

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) =>
        Cached<IReadOnlyList<Location>>("studio:locations", ListTtl, async () =>
        {
            var all = new List<Location>();
            for (var page = 0; page < PageGuard; page++)
            {
                var response = await _gateway.StaffAsync("GetLocations", (token, c) => _client.SiteApi.GetLocations(
                    new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest { SiteId = _siteId, Authorization = token, RequestOffset = all.Count }, cancellationToken: c), ct);
                var items = response.Locations ?? [];
                all.AddRange(items);
                if (items.Count == 0 || all.Count >= (response.PaginationResponse?.TotalResults ?? 0)) return all;
            }
            throw new StudioException(503, "The studio's locations could not be read completely.");
        });

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        Cached<IReadOnlyList<SessionType>>("studio:sessiontypes", ListTtl, async () =>
        {
            var all = new List<SessionType>();
            for (var page = 0; page < PageGuard; page++)
            {
                var response = await _gateway.StaffAsync("GetSessionTypes", (token, c) => _client.SiteApi.GetSessionTypes(
                    new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
                    {
                        SiteId = _siteId, Authorization = token, RequestOnlineOnly = true, RequestOffset = all.Count,
                    }, cancellationToken: c), ct);
                var items = response.SessionTypes ?? [];
                all.AddRange(items);
                if (items.Count == 0 || all.Count >= (response.PaginationResponse?.TotalResults ?? 0)) return all;
            }
            throw new StudioException(503, "The studio's session types could not be read completely.");
        });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        Cached<IReadOnlyList<string>>("studio:referrals", ListTtl, async () =>
        {
            var response = await _gateway.StaffAsync("GetClientReferralTypes", (token, c) => _client.ClientApi.GetClientReferralTypes(
                new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest { SiteId = _siteId, Authorization = token }, cancellationToken: c), ct);
            return (IReadOnlyList<string>)(response.ReferralTypes ?? []);
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) =>
        Cached<IReadOnlyList<string>>("studio:requiredfields", ListTtl, async () =>
        {
            return await _gateway.StaffAsync("GetRequiredClientFields", async (token, c) =>
            {
                var response = await _client.ClientApi.GetRequiredClientFields(
                    new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest { SiteId = _siteId, Authorization = token }, cancellationToken: c);
                return (IReadOnlyList<string>)(response.RequiredClientFields ?? []);
            }, ct);
        });

    private async Task<T> Cached<T>(string key, TimeSpan ttl, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, ttl);
        return value;
    }
}
