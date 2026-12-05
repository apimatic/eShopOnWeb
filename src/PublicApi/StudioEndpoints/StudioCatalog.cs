using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Converts between the studio's wall clock and instants. The only place offsets are decided.</summary>
public static class SiteClock
{
    /// <summary>Attaches the site's offset to a wall-clock time; null when that time does not exist (DST gap).</summary>
    public static DateTimeOffset? FromSiteLocal(TimeZoneInfo zone, DateTime wallClock)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
        {
            return null;
        }

        // An ambiguous time (DST overlap) takes its first, earlier instant.
        var offset = zone.IsAmbiguousTime(unspecified)
            ? zone.GetAmbiguousTimeOffsets(unspecified).Max()
            : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    /// <summary>Same instant, expressed with the site's offset for that moment.</summary>
    public static DateTimeOffset ToSite(TimeZoneInfo zone, DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>
    /// A calendar date as Mindbody must receive it: midnight with the studio's own offset. Mindbody reads an offset
    /// as an instant and converts it to studio time, so any other offset moves the date.
    /// </summary>
    public static DateTimeOffset DateStart(TimeZoneInfo zone, DateTime date)
    {
        var unspecified = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified);
        return FromSiteLocal(zone, unspecified) ?? new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified.AddHours(12)));
    }

    public static DateTime Today(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;
}

public record SessionTypeInfo(int Id, string? Name, bool IsAppointment, int? DefaultLengthMinutes, bool ResourceRequired);

public record SiteFacts(
    TimeZoneInfo Zone,
    IReadOnlyDictionary<int, string?> Locations,
    IReadOnlyList<string> ReferralTypes,
    IReadOnlyList<string> RequiredClientFields,
    IReadOnlyDictionary<int, SessionTypeInfo> SessionTypes,
    DateTimeOffset LoadedAt);

/// <summary>
/// The facts about the studio that decide which values this application may offer or accept: its time zone,
/// locations, referral sources and session types. Cached with expiry; a partial list is never published.
/// </summary>
public class StudioCatalog
{
    private static readonly MindbodyPublicApi.Core.RequestOptions AnonymousHeaders = new()
    {
        Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null)], // the default empty value is not a valid header
    };

    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaxStale = TimeSpan.FromHours(2);

    private readonly MindbodyGateway _gateway;
    private readonly ILogger<StudioCatalog> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SiteFacts? _facts;

    public StudioCatalog(MindbodyGateway gateway, ILogger<StudioCatalog> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<SiteFacts> GetAsync(CancellationToken ct)
    {
        var facts = _facts;
        if (facts is not null && DateTimeOffset.UtcNow - facts.LoadedAt < Fresh)
        {
            return facts;
        }

        await _lock.WaitAsync(ct);
        try
        {
            facts = _facts;
            if (facts is not null && DateTimeOffset.UtcNow - facts.LoadedAt < Fresh)
            {
                return facts;
            }

            try
            {
                _facts = await LoadAsync(ct);
            }
            catch (StudioException) when (facts is not null && DateTimeOffset.UtcNow - facts.LoadedAt < MaxStale)
            {
                _logger.LogWarning("Refreshing the studio facts failed; serving the previous, complete snapshot");
                return facts;
            }

            return _facts;
        }
        finally
        {
            _lock.Release();
        }
    }

    public SessionTypeInfo RequireAppointmentSessionType(SiteFacts facts, int sessionTypeId)
    {
        if (!facts.SessionTypes.TryGetValue(sessionTypeId, out var type) || !type.IsAppointment)
        {
            throw new StudioException(400, "unknown_session_type", $"Session type {sessionTypeId} is not a one-to-one session type the studio offers online.");
        }

        return type;
    }

    public static void RequireLocation(SiteFacts facts, int locationId)
    {
        if (!facts.Locations.ContainsKey(locationId))
        {
            throw new StudioException(400, "unknown_location", $"Location {locationId} is not a location of this studio.");
        }
    }

    private async Task<SiteFacts> LoadAsync(CancellationToken ct)
    {
        var siteId = _gateway.SiteId;
        var client = _gateway.Client;

        var sites = await _gateway.ReadPagesAsync(
            // GetSites has no SiteId header, and a site-bound staff token is refused without one: ask anonymously.
            (_, limit, offset, c) => client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                RequestSiteIds = int.TryParse(siteId, out var numericSiteId) ? [numericSiteId] : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, AnonymousHeaders, c),
            r => r.Sites, r => r.PaginationResponse, 20, ct);
        var locations = await _gateway.ReadPagesAsync(
            (token, limit, offset, c) => client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = siteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Locations, r => r.PaginationResponse, 20, ct);
        var sessionTypes = await _gateway.ReadPagesAsync(
            (token, limit, offset, c) => client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = siteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.SessionTypes, r => r.PaginationResponse, 20, ct);

        if (!sites.IsComplete || !locations.IsComplete || !sessionTypes.IsComplete)
        {
            throw new StudioException(503, "site_catalog_incomplete", "The studio's schedule data could not be read completely. Try again.", 10);
        }

        var referral = await _gateway.RunAsync((token, c) => client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = siteId,
            Authorization = token,
        }, cancellationToken: c), false, ct);
        var required = await _gateway.RunAsync((token, c) => client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = siteId,
            Authorization = token,
        }, cancellationToken: c), false, ct);

        var site = sites.Items.FirstOrDefault(s => s.Id.HasValue && s.Id.Value.ToString() == siteId) ?? sites.Items.FirstOrDefault();
        var zone = ResolveZone(site?.TimeZone);

        return new SiteFacts(
            zone,
            locations.Items.Where(l => l.Id.HasValue).GroupBy(l => l.Id!.Value).ToDictionary(g => g.Key, g => g.First().Name),
            referral.ReferralTypes ?? [],
            required.RequiredClientFields ?? [],
            sessionTypes.Items.Where(t => t.Id.HasValue).GroupBy(t => t.Id!.Value).ToDictionary(
                g => g.Key,
                g => new SessionTypeInfo(g.Key, g.First().Name, g.First().Type == Type1.Appointment, g.First().DefaultTimeLength, g.First().ResourceRequired == true)),
            DateTimeOffset.UtcNow);
    }

    private static TimeZoneInfo ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new StudioException(503, "site_time_zone_unknown", "The studio's time zone could not be determined.", 30);
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows) && windows is not null)
            {
                return TimeZoneInfo.FindSystemTimeZoneById(windows);
            }

            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana is not null)
            {
                return TimeZoneInfo.FindSystemTimeZoneById(iana);
            }

            throw new StudioException(503, "site_time_zone_unknown", "The studio's time zone could not be determined.", 30, ex);
        }
    }
}
