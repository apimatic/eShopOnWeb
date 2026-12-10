using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Reference data of the studio (time zone, locations, session types, referral types), cached with a
/// time limit so a process that runs for weeks still sees changes.
/// </summary>
public sealed class StudioReference
{
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(15);

    private readonly MindbodyGateway _gateway;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioReference> _logger;

    public StudioReference(MindbodyGateway gateway, IMemoryCache cache, ILogger<StudioReference> logger)
    {
        _gateway = gateway;
        _cache = cache;
        _logger = logger;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = await _cache.GetOrCreateAsync("studio:zone", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ZoneTtl;
            var response = await _gateway.CallAsync("GetSites", token => _gateway.Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = new[] { int.Parse(_gateway.SiteId) },
            }, new MindbodyPublicApi.Core.RequestOptions
            {
                // GetSites' request record has no SiteId member, but Mindbody still wants the SiteId header.
                Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _gateway.SiteId) },
            }, ct), ct);

            var id = response.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(502, "The studio's time zone is not available.");
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError("Unknown studio time zone id {ZoneId}", id);
                throw new StudioException(502, "The studio's time zone is not recognised.", ex);
            }
        });
        return zone!;
    }

    public async Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct)
    {
        var list = await _cache.GetOrCreateAsync("studio:locations", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ListTtl;
            var (items, complete) = await _gateway.PageAsync(
                (offset, limit) => _gateway.CallAsync("GetLocations", token => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
                {
                    Authorization = token, SiteId = _gateway.SiteId, RequestLimit = limit, RequestOffset = offset
                }, cancellationToken: ct), ct),
                r => r.Locations, r => r.PaginationResponse?.TotalResults);
            if (!complete) throw new StudioException(502, "The studio's locations could not be read completely.");
            return (IReadOnlyList<Location>)items;
        });
        return list!;
    }

    public async Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        var list = await _cache.GetOrCreateAsync("studio:sessiontypes", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ListTtl;
            var (items, complete) = await _gateway.PageAsync(
                (offset, limit) => _gateway.CallAsync("GetSessionTypes", token => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    Authorization = token, SiteId = _gateway.SiteId, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset
                }, cancellationToken: ct), ct),
                r => r.SessionTypes, r => r.PaginationResponse?.TotalResults);
            if (!complete) throw new StudioException(502, "The studio's session types could not be read completely.");
            return (IReadOnlyList<SessionType>)items;
        });
        return list!;
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var list = await _cache.GetOrCreateAsync("studio:referrals", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ListTtl;
            var r = await _gateway.CallAsync("GetClientReferralTypes", token => _gateway.Client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { Authorization = token, SiteId = _gateway.SiteId }, cancellationToken: ct), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes?.ToList() ?? new List<string>());
        });
        return list!;
    }

    // ---- wire time handling: kept in one place --------------------------------------------------------

    /// <summary>
    /// Turns a date-time read from Mindbody into the real instant. Mindbody sends the site's wall clock
    /// without an offset, so the offset the deserializer attached is ignored and the clock reading is
    /// interpreted in the site's time zone.
    /// </summary>
    public static DateTimeOffset ToInstant(DateTimeOffset wire, TimeZoneInfo zone) => FromLocal(wire.DateTime, zone);

    /// <summary>Site wall-clock time to the instant, with the site's offset for that moment (DST aware).</summary>
    public static DateTimeOffset FromLocal(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
            local = local.AddHours(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    /// <summary>Expresses an instant with the site's offset.</summary>
    public static DateTimeOffset InSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);
}
