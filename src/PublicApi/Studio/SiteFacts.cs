using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed record SiteSnapshot(StudioTime Time, IReadOnlyList<Location> Locations,
    IReadOnlyList<SessionType> SessionTypes, IReadOnlyList<string> ReferralTypes, DateTimeOffset LoadedAt);

/// <summary>
/// The legal sets for caller-supplied values: site time zone, locations, session types, referral sources.
/// Cached; a refresh that fails or is cut short keeps the previous complete snapshot.
/// </summary>
public sealed class SiteFacts
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);
    public const int PageSize = 100;
    public const int MaxPages = 20;

    private readonly MindbodyGateway _mb;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SiteSnapshot? _snapshot;

    public SiteFacts(MindbodyGateway mb) => _mb = mb;

    public async Task<SiteSnapshot> GetAsync(CancellationToken ct)
    {
        var s = _snapshot;
        if (s is not null && DateTimeOffset.UtcNow - s.LoadedAt < MaxAge) return s;

        await _gate.WaitAsync(ct);
        try
        {
            s = _snapshot;
            if (s is not null && DateTimeOffset.UtcNow - s.LoadedAt < MaxAge) return s;
            try
            {
                _snapshot = await LoadAsync(ct);
            }
            catch (StudioException) when (s is not null)
            {
                return s;   // keep serving the last complete snapshot
            }
            return _snapshot!;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SiteSnapshot> LoadAsync(CancellationToken ct)
    {
        var siteId = _mb.SiteId;

        var sites = await _mb.ReadAsync("GetSites", (token, ro) => _mb.Client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = token },
            // this operation's request record has no site-id member, so the header goes on the call
            new MindbodyPublicApi.Core.RequestOptions { MaxRetries = ro?.MaxRetries, Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", siteId)] }, ct), ct);
        var tzId = sites.Sites?.FirstOrDefault(x => x.Id?.ToString() == siteId)?.TimeZone
                   ?? sites.Sites?.FirstOrDefault()?.TimeZone;
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(tzId ?? throw new TimeZoneNotFoundException());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(502, "The studio's time zone is not available.", inner: ex);
        }

        var locations = await Pages<Location>(async offset =>
        {
            var r = await _mb.ReadAsync("GetLocations", (token, ro) => _mb.Client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = siteId, Authorization = token, RequestLimit = PageSize, RequestOffset = offset }, ro, ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });

        var sessionTypes = await Pages<SessionType>(async offset =>
        {
            var r = await _mb.ReadAsync("GetSessionTypes", (token, ro) => _mb.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest { SiteId = siteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = offset }, ro, ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });

        var referral = await _mb.ReadAsync("GetClientReferralTypes", (token, ro) => _mb.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = siteId, Authorization = token }, ro, ct), ct);

        return new SiteSnapshot(new StudioTime(zone), locations, sessionTypes, referral.ReferralTypes ?? [], DateTimeOffset.UtcNow);
    }

    /// <summary>Walks every page; throws rather than publish a partial set.</summary>
    internal static async Task<IReadOnlyList<T>> Pages<T>(Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(all.Count);
            if (items is null || items.Count == 0) return all;
            all.AddRange(items);
            if (total is null ? items.Count < PageSize : all.Count >= total) return all;
        }
        throw new StudioException(502, "The studio system returned more data than expected.");
    }
}
