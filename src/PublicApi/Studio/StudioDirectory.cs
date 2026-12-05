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
/// The sets of values the studio offers (locations, session types, referral types, required client fields),
/// read from Mindbody and cached briefly. Callers' input is checked against these before any write.
/// </summary>
public class StudioDirectory
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private readonly StudioGateway _gateway;
    private readonly IMemoryCache _cache;

    public StudioDirectory(StudioGateway gateway, IMemoryCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    public Task<IReadOnlyList<Location>> LocationsAsync(CancellationToken ct) => Cached("locations", async () =>
    {
        var (items, _, _) = await StudioPaging.ReadAll(
            (offset, limit) => _gateway.Staff((token, t) => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestOffset = offset,
                RequestLimit = limit,
            }, cancellationToken: t), ct),
            r => r.Locations, r => r.PaginationResponse?.TotalResults);
        return (IReadOnlyList<Location>)items;
    });

    /// <summary>Appointment-type session types that can be booked online.</summary>
    public Task<IReadOnlyList<SessionType>> SessionTypesAsync(CancellationToken ct) => Cached("sessiontypes", async () =>
    {
        var (items, _, _) = await StudioPaging.ReadAll(
            (offset, limit) => _gateway.Staff((token, t) => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestOffset = offset,
                RequestLimit = limit,
            }, cancellationToken: t), ct),
            r => r.SessionTypes, r => r.PaginationResponse?.TotalResults);
        return (IReadOnlyList<SessionType>)items
            .Where(s => s.Id is not null && s.Type is not null && s.Type.Is("Appointment"))
            .ToList();
    });

    public Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct) => Cached("referrals", async () =>
    {
        var r = await _gateway.Staff((token, t) => _gateway.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
        }, cancellationToken: t), ct);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? new List<string>());
    });

    public Task<IReadOnlyList<string>> RequiredClientFieldsAsync(CancellationToken ct) => Cached("requiredfields", async () =>
    {
        var r = await _gateway.Staff((token, t) => _gateway.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
        }, cancellationToken: t), ct);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? new List<string>());
    });

    private async Task<T> Cached<T>(string key, Func<Task<T>> load)
    {
        if (_cache.TryGetValue("studio:" + key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set("studio:" + key, value, Ttl);
        return value;
    }
}

/// <summary>Reads a Limit/Offset list to its end, with a page cap so a misbehaving provider cannot spin forever.</summary>
public static class StudioPaging
{
    public const int PageSize = 100;

    public static async Task<(List<T> Items, int? Total, bool Truncated)> ReadAll<TPage, T>(
        Func<int, int, Task<TPage>> fetch,
        Func<TPage, IReadOnlyList<T>?> items,
        Func<TPage, int?> total,
        int maxPages = 20)
    {
        var all = new List<T>();
        int? reportedTotal = null;
        for (var page = 0; page < maxPages; page++)
        {
            var response = await fetch(all.Count, PageSize);
            var batch = items(response);
            reportedTotal = total(response) ?? reportedTotal;
            if (batch is null || batch.Count == 0) return (all, reportedTotal, false);
            all.AddRange(batch);
            if (reportedTotal is not null && all.Count >= reportedTotal) return (all, reportedTotal, false);
            if (reportedTotal is null && batch.Count < PageSize) return (all, reportedTotal, false);
        }

        return (all, reportedTotal, true);
    }
}
