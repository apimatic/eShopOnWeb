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
/// Facts about the studio that rarely change: its time zone, locations, session types and the
/// referral types and required fields for new clients. Cached briefly; a list built from a cut-short
/// walk is never used to reject a value.
/// </summary>
public class StudioReference
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private readonly StudioGateway _gateway;
    private readonly IMemoryCache _cache;

    public StudioReference(StudioGateway gateway, IMemoryCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    public sealed record Complete<T>(IReadOnlyList<T> Items, bool IsComplete);

    /// <summary>The studio's time zone. Mindbody sends class and availability times as site-local wall-clock.</summary>
    public async Task<TimeZoneInfo> GetZoneAsync()
    {
        var key = "studio:zone:" + _gateway.SiteId;
        if (_cache.TryGetValue(key, out TimeZoneInfo? cached) && cached is not null) return cached;

        // GetSites answers only when no staff token accompanies it (a token for a site is refused for "another" site)
        var noAuth = new RequestOptions { Headers = [new HeaderParam("authorization", null)] };
        var response = await _gateway.CallAnonymousAsync("GetSites", ct => _gateway.Client.SiteApi.GetSites(
            new GetSitesOperationRequest { RequestSiteIds = int.TryParse(_gateway.SiteId, out var id) ? [id] : null },
            noAuth, ct));
        var name = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(name))
            throw StudioException.Unavailable("The studio's time zone is not known.");
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(name); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw StudioException.Unavailable("The studio's time zone could not be resolved.", ex);
        }
        _cache.Set(key, zone, TimeSpan.FromHours(6));
        return zone;
    }

    public Task<Complete<Location>> GetLocationsAsync() => CachedAsync("locations", async () =>
    {
        var (items, truncated, _) = await _gateway.PageAsync("GetLocations",
            (auth, limit, offset, ct) => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = _gateway.SiteId, Authorization = auth, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct),
            r => r.Locations, r => r.PaginationResponse);
        return new Complete<Location>(items, !truncated);
    });

    public Task<Complete<SessionType>> GetSessionTypesAsync() => CachedAsync("sessiontypes", async () =>
    {
        var (items, truncated, _) = await _gateway.PageAsync("GetSessionTypes",
            (auth, limit, offset, ct) => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = _gateway.SiteId, Authorization = auth, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct),
            r => r.SessionTypes, r => r.PaginationResponse);
        return new Complete<SessionType>(items, !truncated);
    });

    public Task<Complete<string>> GetReferralTypesAsync() => CachedAsync("referrals", async () =>
    {
        var r = await _gateway.CallAsync("GetClientReferralTypes", (auth, ct) => _gateway.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = auth }, cancellationToken: ct));
        return new Complete<string>(r.ReferralTypes ?? [], true);
    });

    public Task<Complete<string>> GetRequiredClientFieldsAsync() => CachedAsync("requiredfields", async () =>
    {
        var r = await _gateway.CallAsync("GetRequiredClientFields", (auth, ct) => _gateway.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gateway.SiteId, Authorization = auth }, cancellationToken: ct));
        return new Complete<string>(r.RequiredClientFields ?? [], true);
    });

    /// <summary>Client indexes the studio insists on (business mode); the shopper cannot be asked to pick them.</summary>
    public Task<Complete<ClientIndex>> GetRequiredClientIndexesAsync() => CachedAsync("requiredindexes", async () =>
    {
        var r = await _gateway.CallAsync("GetClientIndexes", (auth, ct) => _gateway.Client.ClientApi.GetClientIndexes(
            new GetClientIndexesOperationRequest { SiteId = _gateway.SiteId, Authorization = auth, RequestRequiredOnly = true }, cancellationToken: ct));
        return new Complete<ClientIndex>(r.ClientIndexes ?? [], true);
    });

    private async Task<T> CachedAsync<T>(string name, Func<Task<T>> load)
    {
        var key = "studio:" + name + ":" + _gateway.SiteId;
        if (_cache.TryGetValue(key, out T? cached) && cached is not null) return cached;
        var value = await load();
        _cache.Set(key, value, Ttl);
        return value;
    }

    // ---- time helpers: Mindbody wall-clock <-> instants in the studio's zone ----

    /// <summary>
    /// Takes the wall-clock digits of a time Mindbody sent (the SDK labels offset-less values with an offset
    /// that is NOT the studio's, so only the digits are trustworthy) and puts them in the studio's zone.
    /// </summary>
    public static DateTimeOffset FromSiteLocal(DateTimeOffset sdkValue, TimeZoneInfo zone) =>
        FromSiteLocal(DateTime.SpecifyKind(sdkValue.DateTime, DateTimeKind.Unspecified), zone);

    public static DateTimeOffset FromSiteLocal(DateTime wallClock, TimeZoneInfo zone)
    {
        wallClock = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wallClock)) wallClock = wallClock.AddHours(1); // spring-forward gap
        var offset = zone.IsAmbiguousTime(wallClock) ? zone.GetAmbiguousTimeOffsets(wallClock).Max() : zone.GetUtcOffset(wallClock);
        return new DateTimeOffset(wallClock, offset);
    }

    /// <summary>
    /// A calendar day as a request parameter. Mindbody reads these as instants and converts them to the studio zone,
    /// so the instant must fall on that day IN THE STUDIO ZONE (local noon does, whatever way the day is read).
    /// </summary>
    public static DateTimeOffset DateRequest(DateOnly date, TimeZoneInfo zone) =>
        FromSiteLocal(date.ToDateTime(new TimeOnly(12, 0)), zone);
}
