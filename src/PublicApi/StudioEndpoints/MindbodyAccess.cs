using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Everything that talks to Mindbody goes through here: the staff user token (issued, cached, refreshed before
/// it expires so the app keeps working for weeks), the total time budget, the translation of SDK failures into
/// <see cref="StudioException"/> and the cached site facts (time zone, locations, session types, programs).
/// </summary>
public class MindbodyAccess
{
    /// <summary>The total time one request may spend on Mindbody.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SiteFactsTtl = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyAccess> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpiresUtc;

    public MindbodyAccess(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        IMemoryCache cache, ILogger<MindbodyAccess> logger)
    {
        _client = client;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>A cancellation token carrying the request's total budget. It is not tied to the caller's connection, so a
    /// write is never abandoned half way because a mobile client gave up waiting.</summary>
    public static CancellationTokenSource NewBudget(TimeSpan? budget = null) => new(budget ?? Budget);

    // ---- staff token ----------------------------------------------------------------------------------------

    private async Task<string> GetTokenAsync(string? rejected, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var stillGood = _token is not null && _token != rejected
                && DateTimeOffset.UtcNow < _tokenExpiresUtc - TokenRefreshMargin;
            if (stillGood) return _token!;

            var s = _settings.CurrentValue;
            IssueResponse issued;
            try
            {
                issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The studio's own credentials were refused or the studio could not be reached: not the shopper's fault.
                _logger.LogError(ex, "Mindbody staff token could not be issued");
                throw new StudioException(503, "studio_unavailable", "The studio system is temporarily unavailable.", ex);
            }
            if (string.IsNullOrEmpty(issued.AccessToken))
                throw new StudioException(503, "studio_unavailable", "The studio system is temporarily unavailable.");

            _token = issued.AccessToken;
            _tokenExpiresUtc = issued.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>
    /// Runs one SDK call with the staff token. A 401/403 means the token is no longer accepted (nothing was
    /// processed): a fresh token is issued and the call is made once more. SDK failures are translated.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        try
        {
            var token = await GetTokenAsync(null, ct);
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Mindbody answered {Status}; refreshing the staff token", (int)ex.StatusCode);
                token = await GetTokenAsync(token, ct);
                return await call(token);
            }
        }
        catch (StudioException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Translate(ex);
        }
    }

    // ---- error translation ----------------------------------------------------------------------------------

    /// <summary>The write may have reached Mindbody: no usable answer, or a 2xx body that could not be read.</summary>
    public static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException or SdkTimeoutException or OperationCanceledException
        || (ex is ResponseDeserializationException r && (int)r.StatusCode is >= 200 and < 300);

    /// <summary>Mindbody's own refusal of the request (a 4xx other than an auth or throttling failure).</summary>
    public static bool IsRefusal(Exception ex) =>
        ex is ApiException a && (int)a.StatusCode is >= 400 and < 500
            && a.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests);

    public StudioException Translate(Exception ex)
    {
        var translated = TranslateCore(ex);
        if (ex is not StudioException)
        {
            translated.MayHaveLanded = IsUnknownOutcome(ex)
                || (ex is ApiException a && (int)a.StatusCode >= 500);
        }
        return translated;
    }

    private StudioException TranslateCore(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException<RawError> api:
                return FromApi(api.StatusCode, api.Error, ex);
            case ApiException api:
                return FromApi(api.StatusCode, null, ex);
            case SdkException or OperationCanceledException:
                _logger.LogWarning(ex, "Mindbody call did not complete");
                return new StudioException(503, "studio_unavailable",
                    "The studio system did not answer in time; please try again.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(503, "studio_unavailable", "The studio system is temporarily unavailable.", ex);
        }
    }

    private StudioException FromApi(HttpStatusCode status, RawError? raw, Exception ex)
    {
        string? code = null, message = null;
        if (raw is not null)
        {
            try
            {
                var body = raw.ReadAsJson<ApiErrorResponseModel>();
                code = body?.Error?.Code;
                message = body?.Error?.Message;
            }
            catch (Exception)
            {
                // not the documented error shape; keep the status only
            }
        }

        var n = (int)status;
        _logger.LogWarning("Mindbody answered {Status} code {Code}: {Message}", n, code, message);
        if (n is 401 or 403 or 429 || n >= 500 || n < 400)
            return new StudioException(503, "studio_unavailable", "The studio system is temporarily unavailable.", ex);
        var http = n is 404 or 409 ? n : 422;
        return new StudioException(http, code ?? "studio_refused",
            string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!, ex);
    }

    // ---- cached site facts ----------------------------------------------------------------------------------

    public async Task<TimeZoneInfo> GetTimeZoneAsync(CancellationToken ct)
    {
        var id = await Cached<string?>("tz", async () =>
        {
            var siteId = int.Parse(SiteId, CultureInfo.InvariantCulture);
            var r = await RunAsync(token => _client.SiteApi.GetSites(
                new GetSitesOperationRequest { RequestSiteIds = [siteId], Authorization = token },
                // GetSites' request record has no SiteId member, but the API needs the siteId header.
                new RequestOptions { Headers = [new HeaderParam("siteId", SiteId)] }, ct), ct);
            return r.Sites?.FirstOrDefault()?.TimeZone;
        });
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(503, "studio_unavailable", "The studio's time zone is not available.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && win is not null)
                return TimeZoneInfo.FindSystemTimeZoneById(win);
            _logger.LogError("Unknown studio time zone {TimeZone}", id);
            throw new StudioException(503, "studio_unavailable", "The studio's time zone is not available.");
        }
    }

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) =>
        Cached<IReadOnlyList<Location>>("locations", async () =>
            (await RunAsync(t => _client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = SiteId, Authorization = t }, cancellationToken: ct), ct))
            .Locations ?? []);

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        Cached<IReadOnlyList<SessionType>>("sessiontypes", async () =>
            (await RunAsync(t => _client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest { SiteId = SiteId, Authorization = t, RequestOnlineOnly = true, RequestLimit = 200 },
                cancellationToken: ct), ct)).SessionTypes ?? []);

    public Task<IReadOnlyList<MindbodyPublicApi.Models.Program>> GetProgramsAsync(CancellationToken ct) =>
        Cached<IReadOnlyList<MindbodyPublicApi.Models.Program>>("programs", async () =>
            (await RunAsync(t => _client.SiteApi.GetPrograms(
                new GetProgramsOperationRequest { SiteId = SiteId, Authorization = t, RequestLimit = 200 },
                cancellationToken: ct), ct)).Programs ?? []);

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        Cached<IReadOnlyList<string>>("referrals", async () =>
            (await RunAsync(t => _client.ClientApi.GetClientReferralTypes(
                new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = t },
                cancellationToken: ct), ct)).ReferralTypes ?? []);

    private async Task<T> Cached<T>(string key, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, SiteFactsTtl);
        return value;
    }
}
