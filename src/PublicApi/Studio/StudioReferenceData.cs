using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's reference data (time zone, locations, referral types, required client fields, session types).
/// Every entry expires after ten minutes, and a caller that misses can force a refresh, so studio changes
/// show up without a restart. Incomplete data is never cached.
/// </summary>
public class StudioReferenceData
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private const int MaxPages = 20;

    private readonly MindbodyGateway _gw;
    private readonly IMemoryCache _cache;

    public StudioReferenceData(MindbodyGateway gateway, IMemoryCache cache)
    {
        _gw = gateway;
        _cache = cache;
    }

    private async Task<T> Cached<T>(string key, bool refresh, Func<Task<T>> load) where T : class
    {
        if (!refresh && _cache.TryGetValue(key, out T? hit) && hit is not null)
            return hit;
        var value = await load();
        _cache.Set(key, value, Ttl);
        return value;
    }

    public Task<TimeZoneInfo> GetSiteZone(CancellationToken ct) => Cached("studio:tz", false, async () =>
    {
        var response = await _gw.Read((token, o) => _gw.Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = new[] { int.Parse(_gw.SiteId, System.Globalization.CultureInfo.InvariantCulture) },
        }, o, ct), ct);
        var name = response.Sites?.FirstOrDefault()?.TimeZone;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(name ?? string.Empty);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            throw new StudioException(503, "SiteTimeZoneUnknown", "The studio's time zone could not be determined.", ex);
        }
    });

    public Task<IReadOnlyList<int>> GetLocationIds(CancellationToken ct, bool refresh = false) =>
        Cached<IReadOnlyList<int>>("studio:locations", refresh, async () =>
        {
            var (items, complete) = await MindbodyGateway.ReadPages<Location>((offset, limit) => Page(ct, (token, o) =>
                _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
                }, o, ct), r => r.Locations, r => r.PaginationResponse?.TotalResults), MaxPages, ct);
            RequireComplete(complete);
            return items.Where(l => l.Id.HasValue).Select(l => l.Id!.Value).ToList();
        });

    public Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct, bool refresh = false) =>
        Cached<IReadOnlyList<string>>("studio:referrals", refresh, async () =>
        {
            var r = await _gw.Read((token, o) => _gw.Client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token }, o, ct), ct);
            return (r.ReferralTypes ?? Array.Empty<string>()).ToList();
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFields(CancellationToken ct) =>
        Cached<IReadOnlyList<string>>("studio:requiredfields", false, async () =>
        {
            var r = await _gw.Read((token, o) => _gw.Client.ClientApi.GetRequiredClientFields(
                new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token }, o, ct), ct);
            return (r.RequiredClientFields ?? Array.Empty<string>()).ToList();
        });

    /// <summary>Online-bookable one-to-one session types by id.</summary>
    public Task<IReadOnlyDictionary<int, SessionType>> GetSessionTypes(CancellationToken ct, bool refresh = false) =>
        Cached<IReadOnlyDictionary<int, SessionType>>("studio:sessiontypes", refresh, async () =>
        {
            var (programs, pc) = await MindbodyGateway.ReadPages<MindbodyPublicApi.Models.Program>((offset, limit) => Page(ct, (token, o) =>
                _gw.Client.SiteApi.GetPrograms(new GetProgramsOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token, RequestScheduleType = RequestScheduleType.Appointment,
                    RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
                }, o, ct), r => r.Programs, r => r.PaginationResponse?.TotalResults), MaxPages, ct);
            RequireComplete(pc);
            var programIds = programs.Where(p => p.Id.HasValue).Select(p => p.Id!.Value).ToList();
            if (programIds.Count == 0)
                return new Dictionary<int, SessionType>();

            var (types, tc) = await MindbodyGateway.ReadPages<SessionType>((offset, limit) => Page(ct, (token, o) =>
                _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token, RequestProgramIDs = programIds,
                    RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
                }, o, ct), r => r.SessionTypes, r => r.PaginationResponse?.TotalResults), MaxPages, ct);
            RequireComplete(tc);
            return types.Where(t => t.Id.HasValue).GroupBy(t => t.Id!.Value).ToDictionary(g => g.Key, g => g.First());
        });

    /// <summary>Looks a session type up; on a miss the cache is refreshed once before answering "not offered".</summary>
    public async Task<SessionType?> FindSessionType(int id, CancellationToken ct)
    {
        var types = await GetSessionTypes(ct);
        if (types.TryGetValue(id, out var hit)) return hit;
        types = await GetSessionTypes(ct, refresh: true);
        return types.TryGetValue(id, out hit) ? hit : null;
    }

    private async Task<(IReadOnlyList<TItem>? Items, int? Total)> Page<TResponse, TItem>(
        CancellationToken ct, Func<string, MindbodyPublicApi.Core.RequestOptions, Task<TResponse>> call,
        Func<TResponse, IReadOnlyList<TItem>?> items, Func<TResponse, int?> total)
    {
        var r = await _gw.Read(call, ct);
        return (items(r), total(r));
    }

    private static void RequireComplete(bool complete)
    {
        if (!complete)
            throw new StudioException(503, "ReferenceDataIncomplete", "The studio's reference data could not be read completely.");
    }
}
