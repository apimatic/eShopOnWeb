using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that calls Mindbody: adds the staff token and site id, bounds every call, translates
/// SDK failures into <see cref="StudioException"/> / <see cref="StudioUnknownOutcomeException"/>, and
/// serves the cached reference data (time zone, locations, session types, referral types).
/// </summary>
public class MindbodyGateway
{
    /// <summary>Total time one caller-visible request may spend on Mindbody.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan RefTtl = TimeSpan.FromMinutes(10);
    public const int PageSize = 100;
    public const int MaxPages = 20;

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, IMemoryCache cache, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>A token that cancels when the caller goes away or the budget is spent.</summary>
    public static CancellationTokenSource Bounded(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    public Task<T> ReadAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> op, CancellationToken ct) =>
        CallAsync(op, null, write: false, ct);

    /// <summary>A write: never resent by the SDK; an unknown outcome is thrown for the caller to settle.</summary>
    public Task<T> WriteAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> op, CancellationToken ct) =>
        CallAsync(op, NoRetry, write: true, ct);

    private async Task<T> CallAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> op,
        RequestOptions? options, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string token;
            try
            {
                token = await _tokens.GetAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not obtain a Mindbody staff token");
                throw new StudioException(503, "The studio service is temporarily unavailable.", ex);
            }

            try
            {
                return await op(token, options, ct);
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 401 && attempt == 0)
            {
                // the token was refused, so nothing was done: take a fresh one and go again once
                await _tokens.InvalidateAsync(token, ct);
            }
            catch (ApiException ex) when (write && (int)ex.StatusCode is >= 200 and < 300)
            {
                // the studio acted but its answer could not be read
                throw new StudioUnknownOutcomeException(ex);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error, ex);
            }
            catch (ApiException ex)
            {
                _logger.LogWarning("Mindbody answered {Status} with an unreadable body", (int)ex.StatusCode);
                throw Translate(ex.StatusCode, null, ex);
            }
            catch (SdkConnectionException ex) when (write)
            {
                throw new StudioUnknownOutcomeException(ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "Mindbody could not be reached");
                throw new StudioException(503, "The studio service is temporarily unavailable.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Mindbody credentials are missing or unusable");
                throw new StudioException(503, "The studio service is temporarily unavailable.", ex);
            }
        }
    }

    private StudioException Translate(HttpStatusCode status, RawError? raw, Exception inner)
    {
        var code = (int)status;
        string? message = null, providerCode = null;
        if (raw is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.ReadAsString());
                if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    message = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    providerCode = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                }
            }
            catch (Exception)
            {
                // not JSON (a gateway page): keep only the status
            }
        }

        _logger.LogWarning("Mindbody refused a call: status {Status}, code {Code}", code, providerCode);

        // our credentials, our quota or provider trouble: not the caller's to fix
        if (code is 401 or 403 or 408 or 425 or 429 || code >= 500)
            return new StudioException(503, "The studio service is temporarily unavailable.", inner);
        if (code == 409)
            return new StudioException(409, message ?? "The studio refused the request because of a conflict.", inner);
        return new StudioException(422, message ?? "The studio could not carry out the request.", inner);
    }

    // ---------- reference data ----------

    /// <summary>The site time zone. Mindbody class and availability times are site-local wall clocks.</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:zone", out TimeZoneInfo? cached) && cached is not null) return cached;

        var site = SiteId;
        var response = await ReadAsync((token, o, c) => _client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = token },
            // GetSites has no SiteId member; without this header Mindbody answers "token site id does not match"
            new RequestOptions { MaxRetries = o?.MaxRetries, Headers = [new HeaderParam("siteId", site)] }, c), ct);

        var name = response.Sites?.FirstOrDefault(s => s.Id?.ToString() == site)?.TimeZone
                   ?? response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException(503, "The studio time zone is not available.");
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(name);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError("Unknown studio time zone {Zone}", name);
            throw new StudioException(503, "The studio time zone is not available.", ex);
        }

        _cache.Set("mb:zone", zone, ZoneTtl);
        return zone;
    }

    /// <summary>A wall-clock reading in the studio zone, as an instant carrying that zone's UTC offset.</summary>
    public static DateTimeOffset? ToSiteTime(DateTimeOffset? wall, TimeZoneInfo zone)
    {
        if (wall is null) return null;
        var clock = DateTime.SpecifyKind(wall.Value.DateTime, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(clock)) clock = clock.AddHours(1); // spring-forward gap
        return new DateTimeOffset(clock, zone.GetUtcOffset(clock));
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
    }

    public Task<IReadOnlyList<MindbodyPublicApi.Models.Location>> GetLocationsAsync(CancellationToken ct) =>
        CachedAsync("mb:locations", async () =>
        {
            var all = new List<MindbodyPublicApi.Models.Location>();
            await foreach (var page in Pages((offset, token, o, c) => _client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = SiteId, Authorization = token, RequestLimit = PageSize, RequestOffset = offset }, o, c),
                r => r.PaginationResponse?.TotalResults, ct))
                all.AddRange(page.Locations ?? []);
            return (IReadOnlyList<MindbodyPublicApi.Models.Location>)all;
        });

    public Task<IReadOnlyList<MindbodyPublicApi.Models.SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        CachedAsync("mb:sessiontypes", async () =>
        {
            var all = new List<MindbodyPublicApi.Models.SessionType>();
            await foreach (var page in Pages((offset, token, o, c) => _client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest { SiteId = SiteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = offset }, o, c),
                r => r.PaginationResponse?.TotalResults, ct))
                all.AddRange(page.SessionTypes ?? []);
            return (IReadOnlyList<MindbodyPublicApi.Models.SessionType>)all;
        });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        CachedAsync("mb:referrals", async () =>
        {
            var r = await ReadAsync((token, o, c) => _client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = token }, o, c), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes?.ToList() ?? []);
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) =>
        CachedAsync("mb:requiredfields", async () =>
        {
            var r = await ReadAsync((token, o, c) => _client.ClientApi.GetRequiredClientFields(
                new GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = token }, o, c), ct);
            return (IReadOnlyList<string>)(r.RequiredClientFields?.ToList() ?? []);
        });

    private async Task<T> CachedAsync<T>(string key, Func<Task<T>> load) where T : class
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, RefTtl);
        return value;
    }

    /// <summary>
    /// Walks an offset-paged read up to <see cref="MaxPages"/> pages. Running out of pages throws:
    /// a partial reference list must never look complete.
    /// </summary>
    public async IAsyncEnumerable<T> Pages<T>(
        Func<int, string, RequestOptions?, CancellationToken, Task<T>> fetch, Func<T, int?> total,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var result = await ReadAsync((token, opt, c) => fetch(o, token, opt, c), ct);
            yield return result;
            offset += PageSize;
            if (offset >= (total(result) ?? 0)) yield break;
        }
        throw new StudioException(503, "The studio list is too long to read completely.");
    }
}
