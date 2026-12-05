using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Result of walking a paged provider list: the items and whether the walk reached the end.</summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, bool IsComplete, int? TotalResults);

public static class Paging
{
    public const int PageSize = 100;
    public const int MaxPages = 50;

    /// <summary>
    /// Walks limit/offset pages until the provider's total is reached or a page comes back empty. Bounded by a page cap
    /// and by <paramref name="ct"/>; hitting either bound is reported through <see cref="PagedResult{T}.IsComplete"/>.
    /// </summary>
    public static async Task<PagedResult<T>> WalkAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetchPage, CancellationToken ct)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            if (ct.IsCancellationRequested)
                return new PagedResult<T>(all, false, total);

            var offset = all.Count;
            var (items, pageTotal) = await fetchPage(PageSize, offset);
            total = pageTotal ?? total;
            if (items is null || items.Count == 0)
                return new PagedResult<T>(all, true, total ?? all.Count);
            all.AddRange(items);
            if (total is int t && all.Count >= t)
                return new PagedResult<T>(all, true, total);
        }
        return new PagedResult<T>(all, false, total);
    }
}

/// <summary>Locations, session types, referral types and required client fields: read through, cached 5 minutes.</summary>
public class StudioReferenceData
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, (DateTimeOffset At, object Value)> _cache = new();
    private readonly object _lock = new();

    public StudioReferenceData(MindbodyPublicApiClient client, MindbodyGateway gateway,
        IOptionsMonitor<MindbodySettings> settings, TimeProvider clock)
    {
        _client = client;
        _gateway = gateway;
        _settings = settings;
        _clock = clock;
    }

    private string Site => _settings.CurrentValue.SiteId!;

    private async Task<T> CachedAsync<T>(string key, Func<Task<T>> load) where T : class
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var hit) && _clock.GetUtcNow() - hit.At < CacheFor)
                return (T)hit.Value;
        }
        var value = await load();
        lock (_lock)
        {
            _cache[key] = (_clock.GetUtcNow(), value);
        }
        return value;
    }

    private static IReadOnlyList<T> RequireComplete<T>(PagedResult<T> result)
    {
        // An incomplete list must never be used to accept or refuse a value.
        if (!result.IsComplete)
            throw StudioFailure.Unavailable("The studio is temporarily unavailable, try again later.");
        return result.Items;
    }

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct)
        => CachedAsync("locations", async () => RequireComplete(await Paging.WalkAsync<Location>(async (limit, offset) =>
        {
            var r = await _gateway.CallAsync((token, c) => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct)));

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct)
        => CachedAsync("sessiontypes", async () => RequireComplete(await Paging.WalkAsync<SessionType>(async (limit, offset) =>
        {
            var r = await _gateway.CallAsync((token, c) => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct)));

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
        => CachedAsync("referrals", async () =>
        {
            var r = await _gateway.CallAsync((token, c) => _client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { SiteId = Site, Authorization = token }, cancellationToken: c), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes ?? new List<string>());
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
        => CachedAsync("requiredfields", async () =>
        {
            var r = await _gateway.CallAsync((token, c) => _client.ClientApi.GetRequiredClientFields(
                new GetRequiredClientFieldsRequest { SiteId = Site, Authorization = token }, cancellationToken: c), ct);
            return (IReadOnlyList<string>)(r.RequiredClientFields ?? new List<string>());
        });
}
