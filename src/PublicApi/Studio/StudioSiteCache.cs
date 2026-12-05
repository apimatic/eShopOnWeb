using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio offers, read from Mindbody and kept for a short time.</summary>
public class SiteContext
{
    public required TimeZoneInfo TimeZone { get; init; }
    public required HashSet<int> LocationIds { get; init; }
    public required List<string> ReferralTypes { get; init; }
    public required List<string> RequiredClientFields { get; init; }

    /// <summary>Session types that are one-to-one appointments the studio offers online.</summary>
    public required Dictionary<int, SessionType> AppointmentSessionTypes { get; init; }
}

/// <summary>
/// Site facts with a finite lifetime, so the app keeps following studio changes (and time zone rules)
/// without a restart. A failure to read any list fails closed rather than rejecting a legitimate id.
/// </summary>
public class StudioSiteCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15);
    private const int MaxPages = 10;

    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioSiteCache> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SiteContext? _context;
    private DateTimeOffset _loadedAt;

    public StudioSiteCache(MindbodyGateway gateway, ILogger<StudioSiteCache> logger, TimeProvider? time = null)
    {
        _gateway = gateway;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<SiteContext> GetAsync(CancellationToken ct)
    {
        var current = _context;
        if (current is not null && _time.GetUtcNow() - _loadedAt < Ttl) return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_context is not null && _time.GetUtcNow() - _loadedAt < Ttl) return _context;
            _context = await LoadAsync(ct);
            _loadedAt = _time.GetUtcNow();
            return _context;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SiteContext> LoadAsync(CancellationToken ct)
    {
        var siteId = _gateway.SiteId;
        var client = _gateway.Client;

        // GetSites takes the site id as a header only (its request record has no SiteId member).
        var sites = await _gateway.CallAsync("GetSites", (token, c) => client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = token },
            new MindbodyPublicApi.Core.RequestOptions
            {
                Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", siteId)],
            }, c), ct);
        var zoneId = sites.Sites?.FirstOrDefault(s => s.Id?.ToString() == siteId)?.TimeZone
                     ?? sites.Sites?.FirstOrDefault()?.TimeZone;
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId ?? "");
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            _logger.LogError(ex, "The studio's time zone '{Zone}' is not known on this host", zoneId);
            throw new StudioException(503, "The studio's time zone could not be determined.", ex);
        }

        var locations = await ReadAll(_gateway, "GetLocations", async (limit, offset) =>
        {
            var r = await _gateway.CallAsync("GetLocations", (token, c) => client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = siteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, null, c), ct);
            return ((IReadOnlyList<Location>?)r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);

        var programs = await ReadAll(_gateway, "GetPrograms", async (limit, offset) =>
        {
            var r = await _gateway.CallAsync("GetPrograms", (token, c) => client.SiteApi.GetPrograms(
                new GetProgramsOperationRequest
                {
                    SiteId = siteId, Authorization = token, RequestOnlineOnly = true,
                    RequestScheduleType = RequestScheduleType.Appointment, RequestLimit = limit, RequestOffset = offset,
                }, null, c), ct);
            return ((IReadOnlyList<MindbodyPublicApi.Models.Program>?)r.Programs, r.PaginationResponse?.TotalResults);
        }, ct);
        var programIds = programs.Where(p => p.Id is not null).Select(p => p.Id!.Value).ToHashSet();

        var sessionTypes = await ReadAll(_gateway, "GetSessionTypes", async (limit, offset) =>
        {
            var r = await _gateway.CallAsync("GetSessionTypes", (token, c) => client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest
                {
                    SiteId = siteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
                }, null, c), ct);
            return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);

        var referral = await _gateway.CallAsync("GetClientReferralTypes", (token, c) => client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = siteId, Authorization = token }, null, c), ct);
        var required = await _gateway.CallAsync("GetRequiredClientFields", (token, c) => client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = siteId, Authorization = token }, null, c), ct);

        return new SiteContext
        {
            TimeZone = zone,
            LocationIds = locations.Where(l => l.Id is not null).Select(l => l.Id!.Value).ToHashSet(),
            ReferralTypes = referral.ReferralTypes?.ToList() ?? [],
            RequiredClientFields = required.RequiredClientFields?.ToList() ?? [],
            AppointmentSessionTypes = sessionTypes
                .Where(s => s.Id is not null && s.ProgramId is not null && programIds.Contains(s.ProgramId.Value))
                .GroupBy(s => s.Id!.Value).ToDictionary(g => g.Key, g => g.First()),
        };
    }

    // The offered set must be complete: hitting the cap fails closed instead of "not offered".
    private static async Task<List<T>> ReadAll<T>(MindbodyGateway gateway, string name,
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> readPage, CancellationToken ct)
    {
        var result = await gateway.ReadPagesAsync(readPage, MaxPages, ct);
        if (result.Partial)
            throw new StudioException(503, $"The studio's {name} list is too large to check right now.");
        return result.Items;
    }
}
