using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Facts about the studio site: its time zone (Mindbody sends class and availability times as
/// site-local wall-clock time, without an offset), and the sets the app offers (locations, session
/// types, referral types). Cached with a TTL so studio-side changes surface without a restart.
/// </summary>
public sealed class StudioSite
{
    public const int PageSize = 100;
    public const int MaxPages = 200;

    private static readonly TimeSpan FactsTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TimeZoneTtl = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;

    public StudioSite(MindbodyGateway gateway, IMemoryCache cache, TimeProvider time)
    {
        _gateway = gateway;
        _cache = cache;
        _time = time;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    // ---------------------------------------------------------------- time zone

    public async Task<TimeZoneInfo> TimeZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:tz", out TimeZoneInfo? cached) && cached != null)
            return cached;

        // GetSites has no SiteId member, but the staff token is bound to the site: send the header ourselves.
        var siteId = _gateway.SiteId;
        var siteHeader = new MindbodyPublicApi.Core.RequestOptions
        {
            Hooks = [MindbodyPublicApi.Core.Hooks.SdkHook.OnRequest((req, _) => req.Headers.TryAddWithoutValidation("SiteId", siteId))],
        };
        var sites = await _gateway.ReadAsync(token => _gateway.Client.SiteApi.GetSites(
            new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = [int.Parse(siteId, CultureInfo.InvariantCulture)],
            }, siteHeader, ct), ct);

        var id = sites.Sites?.FirstOrDefault()?.TimeZone;
        var tz = id == null ? null : Resolve(id);
        if (tz == null)
            throw new StudioException(503, "The studio's time zone is not available.");

        _cache.Set("studio:tz", tz, TimeZoneTtl);
        return tz;
    }

    private static TimeZoneInfo? Resolve(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }

        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && win != null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception) { }
        }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana != null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception) { }
        }
        return null;
    }

    /// <summary>
    /// Normalises a time read from Mindbody to a date-time carrying the site's UTC offset. The SDK reads an
    /// offset-less wire value with the host's offset; such a value is site wall-clock time. A value that
    /// arrives with a different (explicit) offset is a real instant and keeps it.
    /// </summary>
    public static DateTimeOffset FromProvider(DateTimeOffset raw, TimeZoneInfo site)
    {
        var wall = DateTime.SpecifyKind(raw.DateTime, DateTimeKind.Unspecified);
        var hostOffset = TimeZoneInfo.Local.GetUtcOffset(wall);
        if (raw.Offset == hostOffset)
            return FromWall(wall, site);
        return TimeZoneInfo.ConvertTime(raw, site);
    }

    /// <summary>A site-local wall-clock time as a date-time with the site's offset.</summary>
    public static DateTimeOffset FromWall(DateTime wall, TimeZoneInfo site)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = site.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public static DateTimeOffset ToSite(DateTimeOffset instant, TimeZoneInfo site) => TimeZoneInfo.ConvertTime(instant, site);

    public DateOnly Today(TimeZoneInfo site) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(UtcNow, site).DateTime);

    /// <summary>
    /// A day for a Mindbody date filter: midnight at the site's own offset, because Mindbody converts the
    /// offset it is sent to site time before it takes the date.
    /// </summary>
    public static DateTimeOffset DayParam(DateOnly day, TimeZoneInfo site) => FromWall(day.ToDateTime(TimeOnly.MinValue), site);

    /// <summary>Parses a caller's date or date-time as a site-local day.</summary>
    public static bool TryParseDay(string? text, TimeZoneInfo site, out DateOnly day)
    {
        day = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
            return true;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeLocal, out var dto)
            && HasOffset(text))
        {
            day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, site).DateTime);
            return true;
        }
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            day = DateOnly.FromDateTime(dt);
            return true;
        }
        return false;
    }

    public static bool HasOffset(string text)
    {
        text = text.Trim();
        if (text.EndsWith('Z') || text.EndsWith('z')) return true;
        var t = text.IndexOf('T');
        if (t < 0) t = text.IndexOf(' ');
        if (t < 0) return false;
        var tail = text[(t + 1)..];
        return tail.Contains('+') || tail.LastIndexOf('-') > 0;
    }

    // ---------------------------------------------------------------- offered sets

    public async Task<IReadOnlyList<MindbodyPublicApi.Models.Location>> LocationsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:locations", out IReadOnlyList<MindbodyPublicApi.Models.Location>? cached) && cached != null)
            return cached;

        var (items, complete) = await ReadPagesAsync(async offset =>
        {
            var r = await _gateway.ReadAsync(token => _gateway.Client.SiteApi.GetLocations(
                new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
                {
                    SiteId = _gateway.SiteId, Authorization = token, RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse);
        }, ct);
        if (!complete) throw new StudioException(503, "The studio's locations could not be read completely.");

        _cache.Set("studio:locations", (IReadOnlyList<MindbodyPublicApi.Models.Location>)items, FactsTtl);
        return items;
    }

    /// <summary>The session types the studio offers online and that are one-to-one sessions.</summary>
    public async Task<IReadOnlyList<SessionType>> SessionTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:sessiontypes", out IReadOnlyList<SessionType>? cached) && cached != null)
            return cached;

        var (items, complete) = await ReadPagesAsync(async offset =>
        {
            var r = await _gateway.ReadAsync(token => _gateway.Client.SiteApi.GetSessionTypes(
                new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
                {
                    SiteId = _gateway.SiteId, Authorization = token, RequestOnlineOnly = true,
                    RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct);
        if (!complete) throw new StudioException(503, "The studio's session types could not be read completely.");

        var appointments = items.Where(s => string.Equals(s.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase)).ToList();
        _cache.Set("studio:sessiontypes", (IReadOnlyList<SessionType>)appointments, FactsTtl);
        return appointments;
    }

    public async Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:referrals", out IReadOnlyList<string>? cached) && cached != null)
            return cached;

        var r = await _gateway.ReadAsync(token => _gateway.Client.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
            {
                SiteId = _gateway.SiteId, Authorization = token,
            }, cancellationToken: ct), ct);
        IReadOnlyList<string> types = r.ReferralTypes ?? [];
        _cache.Set("studio:referrals", types, FactsTtl);
        return types;
    }

    // ---------------------------------------------------------------- paging

    /// <summary>
    /// Walks an offset-paged list to the end. Advances by the items actually returned (the requested
    /// limit may not be honoured); <c>complete</c> is false when the page ceiling stopped the walk.
    /// </summary>
    public static async Task<(List<T> Items, bool Complete)> ReadPagesAsync<T>(
        Func<int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var (items, p) = await fetch(offset);
            var count = items?.Count ?? 0;
            if (count > 0) all.AddRange(items!);
            offset += count;
            if (count == 0) return (all, true);
            if (p?.TotalResults is int total && offset >= total) return (all, true);
            if (p?.TotalResults == null && count < PageSize) return (all, true);
        }
        return (all, false);
    }

    // ---------------------------------------------------------------- classes

    /// <summary>
    /// The one rule for "a class a shopper can attend": shown to clients, not cancelled, open for online booking, not over.
    /// Times must already be normalised to the site offset.
    /// </summary>
    public static bool IsOffered(MindbodyPublicApi.Models.Class c, DateTimeOffset end, DateTimeOffset now)
        => c.Id != null && c.Active == true && c.IsCanceled != true && c.IsAvailable == true && end > now;
}
