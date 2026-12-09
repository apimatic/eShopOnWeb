using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Pages a Mindbody list to the end with Limit/Offset (the SDK has no automatic paging here).</summary>
public static class Paging
{
    public const int PAGE_SIZE = 100;
    public const int MAX_PAGES = 100;

    /// <summary>Returns every item and whether the whole list was read (false = a safety ceiling cut it short).</summary>
    public static async Task<(List<T> Items, bool Complete)> AllAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var i = 0; i < MAX_PAGES; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (items, total) = await page(offset, PAGE_SIZE);
            var count = items?.Count ?? 0;
            if (count > 0) all.AddRange(items!);
            offset += count;
            if (count == 0 || (total.HasValue && offset >= total.Value)) return (all, true);
        }
        return (all, false);
    }
}

/// <summary>
/// What the app needs to know about the studio's site: its time zone, locations, referral types and
/// appointment session types. All are cached with a TTL (the app runs for weeks), and a value not found in
/// a cached set is re-read once before it is refused.
/// </summary>
public class StudioSiteContext
{
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(5);

    private readonly MindbodyGateway _gw;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioSiteContext> _logger;

    public StudioSiteContext(MindbodyGateway gw, IMemoryCache cache, ILogger<StudioSiteContext> logger)
    {
        _gw = gw;
        _cache = cache;
        _logger = logger;
    }

    private async Task<T> CachedAsync<T>(string key, TimeSpan ttl, bool refresh, Func<Task<T>> load)
    {
        var cacheKey = "studio:" + _gw.SiteId + ":" + key;
        if (!refresh && _cache.TryGetValue(cacheKey, out T? hit) && hit != null) return hit;
        var value = await load();
        _cache.Set(cacheKey, value, ttl);
        return value;
    }

    // ---- time zone -------------------------------------------------------------------------------

    public Task<TimeZoneInfo> GetTimeZoneAsync(CancellationToken ct) =>
        CachedAsync("tz", ZoneTtl, false, async () =>
        {
            var siteId = int.Parse(_gw.SiteId);
            var sites = await _gw.CallAsync(token => _gw.Client.SiteApi.GetSites(
                new GetSitesOperationRequest { Authorization = token, RequestSiteIds = [siteId] },
                // GetSites has no SiteId member on its request record, but the API still needs the header.
                new RequestOptions { Headers = [new HeaderParam("SiteId", _gw.SiteId)] }, ct), false, ct);
            var id = sites.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? sites.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(503, "The studio's time zone is not known.");
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
                    return TimeZoneInfo.FindSystemTimeZoneById(win!);
                _logger.LogError("Unknown studio time zone id {Id}", id);
                throw new StudioException(503, "The studio's time zone could not be resolved.");
            }
        });

    /// <summary>
    /// Mindbody sends class, visit, appointment and bookable-item times as the site's local wall-clock time
    /// without an offset; the SDK parses that text as if it carried some offset. The wall-clock part is what
    /// Mindbody meant, so it is taken as site-local and given the site's real offset for that date.
    /// </summary>
    public static DateTimeOffset FromProvider(DateTimeOffset providerTime, TimeZoneInfo site)
    {
        var wall = DateTime.SpecifyKind(providerTime.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, OffsetFor(wall, site));
    }

    /// <summary>A site-local wall-clock time to an instant (a time that does not exist rolls forward, an ambiguous one takes the standard offset).</summary>
    public static DateTimeOffset FromSiteLocal(DateTime wall, TimeZoneInfo site)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, OffsetFor(wall, site));
    }

    private static TimeSpan OffsetFor(DateTime wall, TimeZoneInfo site)
    {
        if (site.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return site.IsAmbiguousTime(wall) ? site.BaseUtcOffset : site.GetUtcOffset(wall);
    }

    /// <summary>ISO-8601 date-time with its UTC offset, e.g. 2026-12-10T09:15:00-08:00.</summary>
    public static string Iso(DateTimeOffset t) => t.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A site-local calendar date as the SDK should send it. The SDK serialises an instant as UTC and Mindbody
    /// converts it back to the site's own time before it compares dates, so the instant of the site-local
    /// midnight is what names that date.
    /// </summary>
    public static DateTimeOffset QueryDate(DateOnly d, TimeZoneInfo site) =>
        FromSiteLocal(d.ToDateTime(TimeOnly.MinValue), site);

    /// <summary>A date of birth: a plain date with no zone meaning.</summary>
    public static DateTimeOffset PlainDate(DateOnly d) => new(d.Year, d.Month, d.Day, 0, 0, 0, TimeSpan.Zero);

    // ---- lookups ---------------------------------------------------------------------------------

    public async Task<List<Location>> GetLocationsAsync(bool refresh, CancellationToken ct) =>
        await CachedAsync("locations", ListTtl, refresh, async () =>
            (await Paging.AllAsync<Location>(async (off, lim) =>
            {
                var r = await _gw.CallAsync(t => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = t, RequestLimit = lim, RequestOffset = off,
                }, cancellationToken: ct), false, ct);
                return (r.Locations, r.PaginationResponse?.TotalResults);
            }, ct)).Items);

    public async Task<Location> RequireLocationAsync(int id, CancellationToken ct)
    {
        var found = (await GetLocationsAsync(false, ct)).FirstOrDefault(l => l.Id == id)
            ?? (await GetLocationsAsync(true, ct)).FirstOrDefault(l => l.Id == id);
        return found ?? throw new StudioException(400, $"homeLocationId {id} is not one of the studio's locations.");
    }

    public async Task<List<string>> GetReferralTypesAsync(bool refresh, CancellationToken ct) =>
        await CachedAsync("referrals", ListTtl, refresh, async () =>
        {
            var r = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = t },
                cancellationToken: ct), false, ct);
            return (r.ReferralTypes ?? []).ToList();
        });

    /// <summary>Returns the studio's own spelling of the referral type, or refuses a value it does not offer.</summary>
    public async Task<string> RequireReferralTypeAsync(string value, CancellationToken ct)
    {
        var v = value.Trim();
        var found = (await GetReferralTypesAsync(false, ct)).FirstOrDefault(r => string.Equals(r, v, StringComparison.OrdinalIgnoreCase))
            ?? (await GetReferralTypesAsync(true, ct)).FirstOrDefault(r => string.Equals(r, v, StringComparison.OrdinalIgnoreCase));
        return found ?? throw new StudioException(400,
            "referredBy must be one of the studio's referral types: " + string.Join(", ", await GetReferralTypesAsync(false, ct)));
    }

    public async Task<List<SessionType>> GetAppointmentSessionTypesAsync(bool refresh, CancellationToken ct) =>
        await CachedAsync("sessiontypes", ListTtl, refresh, async () =>
            (await Paging.AllAsync<SessionType>(async (off, lim) =>
            {
                var r = await _gw.CallAsync(t => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = t, RequestOnlineOnly = true, RequestLimit = lim, RequestOffset = off,
                }, cancellationToken: ct), false, ct);
                return (r.SessionTypes, r.PaginationResponse?.TotalResults);
            }, ct)).Items.Where(s => s.Type == Type1.Appointment).ToList());

    /// <summary>A session type the studio offers online as an appointment; anything else is refused.</summary>
    public async Task<SessionType> RequireSessionTypeAsync(int id, CancellationToken ct)
    {
        var found = (await GetAppointmentSessionTypesAsync(false, ct)).FirstOrDefault(s => s.Id == id)
            ?? (await GetAppointmentSessionTypesAsync(true, ct)).FirstOrDefault(s => s.Id == id);
        return found ?? throw new StudioException(400, $"sessionTypeId {id} is not a one-to-one session the studio offers online.");
    }
}
