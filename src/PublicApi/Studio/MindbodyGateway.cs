using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio did not answer (or its answer was unreadable): a write may or may not have happened.</summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string reason, Exception? inner = null)
        : base(424, "studio_no_answer", reason, inner) { }
}

/// <summary>The studio rejected our staff token.</summary>
public class StudioTokenRejectedException : StudioException
{
    public StudioTokenRejectedException(int status, Exception inner)
        : base(424, "studio_login_rejected", "The studio staff login was rejected.", inner)
    {
        Status = status;
    }
    public int Status { get; }
}

public record PagedResult<T>(IReadOnlyList<T> Items, bool IsComplete, int? TotalResults);

/// <summary>
/// Every call to Mindbody goes through here: settings, staff token, one error translation, bounded caches
/// and the site time zone. Nothing here is cached for longer than a few hours, so a long-running process
/// always converges on what the studio currently says.
/// </summary>
public class MindbodyGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 20;

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, IMemoryCache cache, ILogger<MindbodyGateway> logger,
        TimeProvider? time = null)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _cache = cache;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.CurrentValue.SiteId!;
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    // ---------------------------------------------------------------- errors

    /// <summary>Runs one SDK call and turns every SDK failure into a <see cref="StudioException"/>.</summary>
    public async Task<T> Sdk<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            var (code, message) = ReadError(ex.Error);
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Mindbody {Operation} answered HTTP {Status} code={Code}", operation, status, code);
            if (status == 401)
                throw new StudioTokenRejectedException(status, ex);
            if (status == 403)
                throw new StudioTokenRejectedException(status, ex);
            if (status == 429 || status >= 500)
                throw StudioException.Unavailable("The studio system is busy or unavailable; try again shortly.", ex);
            throw new StudioException(422, string.IsNullOrEmpty(code) ? "studio_refused" : code!,
                string.IsNullOrWhiteSpace(message) ? "The studio could not carry out this request." : message!, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Mindbody {Operation} answered HTTP {Status} with an unreadable body", operation, status);
            if (status >= 200 && status < 300)
                throw new StudioUnknownOutcomeException("The studio's answer could not be read.", ex);
            if (status >= 400 && status < 500 && status != 401 && status != 403 && status != 429)
                throw new StudioException(422, "studio_refused", "The studio could not carry out this request.", ex);
            throw StudioException.Unavailable("The studio system is unavailable; try again shortly.", ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogWarning("Mindbody {Operation} got no answer ({Type})", operation, ex.GetType().Name);
            throw new StudioUnknownOutcomeException("The studio system did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody {Operation}: API key not usable", operation);
            throw StudioException.Unavailable("The studio connection is not configured correctly.", ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                string? code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                string? msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (Exception)
        {
            // body was not the documented JSON shape
        }
        return (null, null);
    }

    /// <summary>Runs a call that needs the staff token; a rejected token is replaced once.</summary>
    public async Task<T> WithStaff<T>(string operation, Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetTokenAsync(ct);
        try
        {
            return await Sdk(operation, () => call(token));
        }
        catch (StudioTokenRejectedException ex) when (ex.Status == 401 || ex.Status == 403)
        {
            _logger.LogWarning("Mindbody {Operation}: staff token rejected, re-issuing once", operation);
            var fresh = await _tokens.GetTokenAsync(ct, rejectedToken: token);
            try
            {
                return await Sdk(operation, () => call(fresh));
            }
            catch (StudioTokenRejectedException)
            {
                throw StudioException.Unavailable("The studio staff login is not allowed to do this.");
            }
        }
    }

    // ----------------------------------------------------------------- paging

    /// <summary>
    /// Walks Limit/Offset pages. The SDK has no paging helper for these operations, and the studio documents
    /// no maximum Limit, so the walk advances by what each page returned and stops at <see cref="MaxPages"/>.
    /// A cut-short walk is reported through <c>IsComplete</c>.
    /// </summary>
    public async Task<PagedResult<T>> Walk<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch)
    {
        var all = new List<T>();
        int offset = 0;
        int? total = null;
        for (int page = 0; page < MaxPages; page++)
        {
            var (items, p) = await fetch(PageSize, offset);
            var count = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            total = p?.TotalResults ?? total;
            offset += count;
            if (count == 0) return new(all, true, total ?? all.Count);
            if (total.HasValue && offset >= total.Value) return new(all, true, total);
            if (!total.HasValue && count < PageSize) return new(all, true, all.Count);
        }
        _logger.LogWarning("Mindbody list stopped at the {MaxPages}-page ceiling with {Count} items (total {Total})",
            MaxPages, all.Count, total);
        return new(all, false, total);
    }

    // ------------------------------------------------------------- time zone

    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        var id = await _cache.GetOrCreateAsync("studio:site-tz", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6);
            var resp = await WithStaff("GetSites", token => _client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
                {
                    Authorization = token,
                    RequestSiteIds = [int.Parse(SiteId, System.Globalization.CultureInfo.InvariantCulture)],
                },
                // this operation's request has no SiteId member; a staff token is only valid for its own site
                new MindbodyPublicApi.Core.RequestOptions
                {
                    Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", SiteId)],
                }, cancellationToken: ct), ct);
            var tz = resp.Sites?.FirstOrDefault(x => x.Id.ToString() == SiteId)?.TimeZone;
            if (string.IsNullOrWhiteSpace(tz))
                throw StudioException.Unavailable("The studio did not report its time zone.");
            return tz;
        });
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id!);
        }
        catch (TimeZoneNotFoundException ex)
        {
            _cache.Remove("studio:site-tz");
            throw StudioException.Unavailable("The studio's time zone is not known to this server.", ex);
        }
    }

    /// <summary>The studio sends local wall-clock times without an offset; give them the site's real offset.</summary>
    public static DateTimeOffset AtSite(DateTimeOffset providerValue, TimeZoneInfo zone)
        => AtSite(providerValue.DateTime, zone);

    public static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    public DateTime TodayAtSite(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).Date;

    // ---------------------------------------------------------------- lookups

    private async Task<T> Cached<T>(string key, TimeSpan ttl, Func<Task<T>> create)
        => (await _cache.GetOrCreateAsync(key, e =>
        {
            e.AbsoluteExpirationRelativeToNow = ttl;
            return create();
        }))!;

    public Task<IReadOnlyList<MindbodyPublicApi.Models.Location>> GetLocationsAsync(CancellationToken ct)
        => Cached("studio:locations", TimeSpan.FromMinutes(15), async () =>
        {
            var r = await Walk<MindbodyPublicApi.Models.Location>(async (limit, offset) =>
            {
                var resp = await WithStaff("GetLocations", token => _client.SiteApi.GetLocations(
                    new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
                    {
                    Authorization = token, SiteId = SiteId, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct), ct);
                return (resp.Locations, resp.PaginationResponse);
            });
            if (!r.IsComplete) throw StudioException.Unavailable("The studio's location list could not be read completely.");
            return r.Items;
        });

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct)
        => Cached("studio:session-types", TimeSpan.FromMinutes(15), async () =>
        {
            var r = await Walk<SessionType>(async (limit, offset) =>
            {
                var resp = await WithStaff("GetSessionTypes", token => _client.SiteApi.GetSessionTypes(
                    new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
                    {
                    Authorization = token, SiteId = SiteId, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct), ct);
                return (resp.SessionTypes, resp.PaginationResponse);
            });
            if (!r.IsComplete) throw StudioException.Unavailable("The studio's session type list could not be read completely.");
            return r.Items;
        });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
        => Cached<IReadOnlyList<string>>("studio:referrals", TimeSpan.FromMinutes(15), async () =>
        {
            var resp = await WithStaff("GetClientReferralTypes", token => _client.ClientApi.GetClientReferralTypes(
                new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest {
                    Authorization = token, SiteId = SiteId },
                cancellationToken: ct), ct);
            return resp.ReferralTypes ?? [];
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
        => Cached<IReadOnlyList<string>>("studio:required-fields", TimeSpan.FromMinutes(15), async () =>
        {
            var resp = await WithStaff("GetRequiredClientFields", token => _client.ClientApi.GetRequiredClientFields(
                new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest {
                    Authorization = token, SiteId = SiteId },
                cancellationToken: ct), ct);
            return resp.RequiredClientFields ?? [];
        });

    public Task<T> CachedShort<T>(string key, TimeSpan ttl, Func<Task<T>> create) => Cached(key, ttl, create);

    public void Evict(string key) => _cache.Remove(key);
}
