using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio offers right now: its time zone, locations, session types, referral sources.</summary>
public sealed record StudioSiteFacts(
    TimeZoneInfo Zone,
    IReadOnlyDictionary<int, Location> Locations,
    IReadOnlyDictionary<int, SessionType> SessionTypes,
    IReadOnlyList<string> ReferralTypes,
    DateTimeOffset LoadedAt);

/// <summary>
/// Short-lived cache (a weeks-long process must not hold stale offers). A refresh that cannot read
/// every page fails loudly instead of caching a partial list.
/// </summary>
public sealed class StudioSiteCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private const int PageSize = 100;
    private const int MaxPages = 20;

    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile StudioSiteFacts? _facts;

    public StudioSiteCache(MindbodyGateway gateway) => _gateway = gateway;

    public async Task<StudioSiteFacts> GetAsync(CancellationToken ct)
    {
        var facts = _facts;
        if (facts != null && DateTimeOffset.UtcNow - facts.LoadedAt < Ttl) return facts;

        await _lock.WaitAsync(ct);
        try
        {
            facts = _facts;
            if (facts != null && DateTimeOffset.UtcNow - facts.LoadedAt < Ttl) return facts;
            _facts = facts = await LoadAsync(ct);
            return facts;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<StudioSiteFacts> LoadAsync(CancellationToken ct)
    {
        var siteId = _gateway.SiteId;
        var client = _gateway.Client;

        var sites = await _gateway.CallAsync((auth, c) => client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            RequestSiteIds = new[] { int.Parse(siteId, System.Globalization.CultureInfo.InvariantCulture) },
            Authorization = auth
        }, new MindbodyPublicApi.Core.RequestOptions
        {
            // GetSites has no SiteId member on its request record; the header must still name our site
            Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", siteId) }
        }, c), ct);
        var zoneId = sites.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(zoneId))
        {
            throw new StudioException(502, "The studio's time zone is not available.");
        }
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(502, $"The studio's time zone '{zoneId}' is not known to this server.", ex);
        }

        var locations = await ReadAllAsync(async (offset, c) =>
        {
            var r = await _gateway.CallAsync((auth, cc) => client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = siteId, Authorization = auth, RequestLimit = PageSize, RequestOffset = offset
            }, cancellationToken: cc), c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        var sessionTypes = await ReadAllAsync(async (offset, c) =>
        {
            var r = await _gateway.CallAsync((auth, cc) => client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = siteId, Authorization = auth, RequestLimit = PageSize, RequestOffset = offset, RequestOnlineOnly = true
            }, cancellationToken: cc), c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        var referral = await _gateway.CallAsync((auth, c) => client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = siteId, Authorization = auth }, cancellationToken: c), ct);

        return new StudioSiteFacts(
            zone,
            locations.Where(l => l.Id.HasValue).GroupBy(l => l.Id!.Value).ToDictionary(g => g.Key, g => g.First()),
            sessionTypes.Where(s => s.Id.HasValue).GroupBy(s => s.Id!.Value).ToDictionary(g => g.Key, g => g.First()),
            referral.ReferralTypes ?? new List<string>(),
            DateTimeOffset.UtcNow);
    }

    private static async Task<List<T>> ReadAllAsync<T>(
        Func<int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(page * PageSize, ct);
            var count = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            if (count == 0 || count < PageSize && total is null || (total.HasValue && all.Count >= total.Value) || count < PageSize)
            {
                return all;
            }
        }
        throw new StudioException(502, "The studio's catalogue is too large to read completely.");
    }
}
