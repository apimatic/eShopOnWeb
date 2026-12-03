using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Everything the studio services need from Mindbody that is shared: the SDK client, the staff token with its
/// one-time refresh on a 401, the site time zone and the small lookups the app validates caller input against.
/// </summary>
public class StudioGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 20;

    /// <summary>A write is sent once: the SDK must never resend it.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly IMemoryCache _cache;
    private readonly StudioTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StudioGateway> _logger;

    public MindbodyPublicApiClient Client { get; }
    public ILogger Logger => _logger;

    public StudioGateway(MindbodyPublicApiClient client, StudioTokenProvider tokens, IMemoryCache cache,
        IOptionsMonitor<MindbodySettings> settings, ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _cache = cache;
        _settings = settings;
        _logger = logger;
    }

    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>
    /// Runs a call with the staff token. A 401 means the token was refused (the provider did not process the call),
    /// so the token is replaced once and the call is made again.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 401)
        {
            _logger.LogWarning("Studio refused the staff token; issuing a new one");
            var fresh = await _tokens.RefreshAsync(token, ct);
            return await call(fresh);
        }
    }

    // ---- site lookups (cached with an absolute expiry so a studio edit shows within the TTL) ----

    public async Task<TimeZoneInfo> GetTimeZoneAsync(CancellationToken ct)
    {
        var id = await _cache.GetOrCreateAsync("studio:tz:" + SiteId, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6);
            // GetSites has no SiteId member and must be sent without the user token.
            var r = await Client.SiteApi.GetSites(new GetSitesOperationRequest { RequestSiteIds = [int.Parse(SiteId)] },
                new RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null)] }, ct);
            return r.Sites?.FirstOrDefault()?.TimeZone;
        });
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(503, "The studio did not say which time zone it is in.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(503, "The studio's time zone is not known to this server.", ex);
        }
    }

    public async Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) =>
        (await _cache.GetOrCreateAsync("studio:loc:" + SiteId, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            var all = new List<Location>();
            for (int page = 0, offset = 0; page < MaxPages; page++, offset += PageSize)
            {
                var r = await RunAsync(t => Client.SiteApi.GetLocations(new GetLocationsOperationRequest
                { SiteId = SiteId, Authorization = t, RequestLimit = PageSize, RequestOffset = offset }, cancellationToken: ct), ct);
                all.AddRange(r.Locations ?? []);
                if (offset + PageSize >= (r.PaginationResponse?.TotalResults ?? 0) || (r.Locations?.Count ?? 0) == 0) break;
            }
            return (IReadOnlyList<Location>)all;
        }))!;

    public async Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        (await _cache.GetOrCreateAsync("studio:st:" + SiteId, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            var all = new List<SessionType>();
            for (int page = 0, offset = 0; page < MaxPages; page++, offset += PageSize)
            {
                var r = await RunAsync(t => Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                { SiteId = SiteId, Authorization = t, RequestLimit = PageSize, RequestOffset = offset }, cancellationToken: ct), ct);
                all.AddRange(r.SessionTypes ?? []);
                if (offset + PageSize >= (r.PaginationResponse?.TotalResults ?? 0) || (r.SessionTypes?.Count ?? 0) == 0) break;
            }
            return (IReadOnlyList<SessionType>)all;
        }))!;

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        (await _cache.GetOrCreateAsync("studio:ref:" + SiteId, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            var r = await RunAsync(t => Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            { SiteId = SiteId, Authorization = t }, cancellationToken: ct), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
        }))!;

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) =>
        (await _cache.GetOrCreateAsync("studio:req:" + SiteId, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            var r = await RunAsync(t => Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
            { SiteId = SiteId, Authorization = t }, cancellationToken: ct), ct);
            return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
        }))!;
}

/// <summary>Mindbody sends class and appointment times as the studio's wall-clock time with no offset.</summary>
public static class SiteTime
{
    /// <summary>
    /// The SDK reads an offset-less wire time using this machine's zone; only the wall-clock part is the studio's.
    /// Re-attach the studio zone's offset in force at that instant (DST-correct).
    /// </summary>
    public static DateTimeOffset FromWire(DateTimeOffset wire, TimeZoneInfo site) => FromLocal(wire.DateTime, site);

    public static DateTimeOffset FromLocal(DateTime wall, TimeZoneInfo site)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (site.IsInvalidTime(wall)) wall = wall.AddHours(1);          // skipped by DST: the clock jumped over it
        var offset = site.IsAmbiguousTime(wall)
            ? site.GetAmbiguousTimeOffsets(wall).Max()                  // repeated hour: take the first (DST) one
            : site.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public static DateOnly Today(TimeZoneInfo site) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.Utc, site));

    /// <summary>
    /// A date to send as a date filter. The studio reads the offset we send and converts to its own zone, so the offset
    /// must be the studio's: midnight with any other offset lands on a neighbouring day.
    /// </summary>
    public static DateTimeOffset DateFilter(DateOnly d, TimeZoneInfo site) => FromLocal(d.ToDateTime(TimeOnly.MinValue), site);
}
