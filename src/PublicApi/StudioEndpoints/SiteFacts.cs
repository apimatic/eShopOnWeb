using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public sealed record SiteSnapshot(
    TimeZoneInfo Zone,
    IReadOnlyDictionary<int, Location> Locations,
    IReadOnlyDictionary<int, SessionType> SessionTypes,
    IReadOnlyList<string> ReferralTypes,
    IReadOnlyList<string> RequiredClientFields,
    DateTimeOffset LoadedAt)
{
    /// <summary>The site-local wall time as an instant with the site's UTC offset (DST-aware).</summary>
    public DateTimeOffset At(DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = Zone.IsInvalidTime(wall) ? Zone.BaseUtcOffset : Zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime);
    public DateTime Now => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime;
}

/// <summary>
/// Studio facts that rarely change (zone, locations, session types, referral types, required client
/// fields). Refreshed on a timer so a weeks-long process picks up studio changes; a failed or capped
/// load is never stored.
/// </summary>
public sealed class SiteFacts
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15);
    private const int PageSize = 200;
    private const int MaxPages = 20;

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenService _tokens;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SiteSnapshot? _snapshot;

    public SiteFacts(MindbodyPublicApiClient client, StaffTokenService tokens)
    {
        _client = client;
        _tokens = tokens;
    }

    public async Task<SiteSnapshot> GetAsync(CancellationToken ct)
    {
        if (_snapshot is { } s && DateTimeOffset.UtcNow - s.LoadedAt < Ttl) return s;
        await _gate.WaitAsync(ct);
        try
        {
            if (_snapshot is { } s2 && DateTimeOffset.UtcNow - s2.LoadedAt < Ttl) return s2;
            _snapshot = await LoadAsync(ct);
            return _snapshot;
        }
        finally { _gate.Release(); }
    }

    private async Task<SiteSnapshot> LoadAsync(CancellationToken ct)
    {
        var siteId = _tokens.SiteId;

        var sites = await _tokens.WithToken(t => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = t,
            RequestSiteIds = int.TryParse(siteId, out var sid) ? new[] { sid } : null,
        }, new RequestOptions { Headers = new[] { new HeaderParam("SiteId", siteId) } }, ct), ct);
        var tzId = sites.Sites?.FirstOrDefault()?.TimeZone;
        var zone = ResolveZone(tzId)
            ?? throw new StudioException(503, "The studio's time zone could not be determined.");

        var locations = new Dictionary<int, Location>();
        for (int page = 0, offset = 0; ; page++)
        {
            if (page >= MaxPages) throw new StudioException(503, "The studio's locations could not be read completely.");
            var o = offset;
            var r = await _tokens.WithToken(t => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = siteId, Authorization = t, RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: ct), ct);
            var items = r.Locations ?? new List<Location>();
            foreach (var l in items) if (l.Id is { } id) locations[id] = l;
            offset += items.Count;
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) break;
        }

        var types = new Dictionary<int, SessionType>();
        for (int page = 0, offset = 0; ; page++)
        {
            if (page >= MaxPages) throw new StudioException(503, "The studio's session types could not be read completely.");
            var o = offset;
            var r = await _tokens.WithToken(t => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = siteId, Authorization = t, RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: ct), ct);
            var items = r.SessionTypes ?? new List<SessionType>();
            foreach (var st in items) if (st.Id is { } id) types[id] = st;
            offset += items.Count;
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) break;
        }

        var referral = await _tokens.WithToken(t => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = siteId, Authorization = t }, cancellationToken: ct), ct);
        var required = await _tokens.WithToken(t => _client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = siteId, Authorization = t }, cancellationToken: ct), ct);

        return new SiteSnapshot(zone, locations, types,
            referral.ReferralTypes?.ToList() ?? new List<string>(),
            required.RequiredClientFields?.ToList() ?? new List<string>(),
            DateTimeOffset.UtcNow);
    }

    private static TimeZoneInfo? ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { /* try the other id family */ }
        try
        {
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana)) return TimeZoneInfo.FindSystemTimeZoneById(iana);
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win)) return TimeZoneInfo.FindSystemTimeZoneById(win);
        }
        catch (Exception) { }
        return null;
    }
}
