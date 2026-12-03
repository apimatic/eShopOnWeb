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
/// Slow-changing studio data (site time zone, locations, session types, referral sources, required client
/// fields). Everything is cached with an expiry, so a long-running process follows studio changes; if a
/// refresh fails the last good value is served for a limited time.
/// </summary>
public sealed class StudioReferenceData
{
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(1);
    private static readonly TimeSpan StaleGrace = TimeSpan.FromHours(6);
    public const int PageSize = 100;
    public const int MaxPages = 50;

    private readonly MindbodyGateway _gateway;
    private readonly IMemoryCache _cache;

    public StudioReferenceData(MindbodyGateway gateway, IMemoryCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    private async Task<T> Cached<T>(string key, Func<CancellationToken, Task<T>> load, CancellationToken ct)
    {
        key = "studio:" + key;
        if (_cache.TryGetValue(key, out T? hit) && hit is not null)
            return hit;
        try
        {
            var value = await load(ct).ConfigureAwait(false);
            _cache.Set(key, value, Fresh);
            _cache.Set(key + ":lastgood", value, Fresh + StaleGrace);
            return value;
        }
        catch (StudioException) when (_cache.TryGetValue(key + ":lastgood", out T? old) && old is not null)
        {
            return old;
        }
    }

    /// <summary>Walks every page of a read; a read that would exceed the ceiling fails rather than truncating.</summary>
    public static async Task<(List<T> Items, bool Complete)> Walk<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, int maxPages, CancellationToken ct)
    {
        var all = new List<T>();
        for (var i = 0; i < maxPages; i++)
        {
            ct.ThrowIfCancellationRequested();
            var offset = i * PageSize;
            var (items, total) = await page(PageSize, offset).ConfigureAwait(false);
            var n = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            if (n == 0 || (total is not null && offset + n >= total) || (total is null && n < PageSize))
                return (all, true);
        }
        return (all, false);
    }

    public Task<TimeZoneInfo> GetSiteZone(CancellationToken ct) => Cached("zone", async c =>
    {
        if (!int.TryParse(_gateway.SiteId, out var siteId))
            throw new StudioException(503, "Mindbody:SiteId is not a number.", StudioFailure.Unavailable);
        var response = await _gateway.Staff((tok, t) => _gateway.Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = tok,
            RequestSiteIds = [siteId],
        }, new MindbodyPublicApi.Core.RequestOptions
        {
            // this operation's request record has no SiteId member; the site header is set per call
            Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _gateway.SiteId)],
        }, cancellationToken: t), c).ConfigureAwait(false);
        var id = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(503, "The studio's time zone is unavailable.", StudioFailure.Unavailable);
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(503, "The studio's time zone is unavailable.", StudioFailure.Unavailable, ex);
        }
    }, ct);

    public Task<IReadOnlyList<Location>> GetLocations(CancellationToken ct) => Cached<IReadOnlyList<Location>>("locations", async c =>
    {
        var (items, complete) = await Walk<Location>(async (limit, offset) =>
        {
            var r = await _gateway.Staff((tok, t) => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = tok,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), c).ConfigureAwait(false);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, MaxPages, c).ConfigureAwait(false);
        if (!complete) throw new StudioException(503, "The studio's locations are too many to validate.", StudioFailure.Unavailable);
        return items;
    }, ct);

    public Task<IReadOnlyList<SessionType>> GetSessionTypes(CancellationToken ct) => Cached<IReadOnlyList<SessionType>>("sessiontypes", async c =>
    {
        var (items, complete) = await Walk<SessionType>(async (limit, offset) =>
        {
            var r = await _gateway.Staff((tok, t) => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = tok,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), c).ConfigureAwait(false);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, MaxPages, c).ConfigureAwait(false);
        if (!complete) throw new StudioException(503, "The studio's session types are too many to validate.", StudioFailure.Unavailable);
        return items;
    }, ct);

    public Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct) => Cached<IReadOnlyList<string>>("referrals", async c =>
    {
        var r = await _gateway.Staff((tok, t) => _gateway.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = tok,
        }, cancellationToken: t), c).ConfigureAwait(false);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
    }, ct);

    public Task<IReadOnlyList<string>> GetRequiredClientFields(CancellationToken ct) => Cached<IReadOnlyList<string>>("requiredfields", async c =>
    {
        var r = await _gateway.Staff((tok, t) => _gateway.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = tok,
        }, cancellationToken: t), c).ConfigureAwait(false);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
    }, ct);
}
