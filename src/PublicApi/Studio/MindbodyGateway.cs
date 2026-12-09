using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place the app talks to Mindbody. It owns the staff user token (issued, cached and re-issued
/// before it expires), the per-request time budget, the translation of SDK failures into
/// <see cref="StudioException"/> and the TTL caches of site-level reference data.
/// </summary>
public class MindbodyGateway
{
    /// <summary>The whole time one endpoint call may spend on Mindbody. Kept below the mobile app's own wait.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan TokenSkew = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TokenFallbackLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SiteTtl = TimeSpan.FromMinutes(30);
    private const int PageSize = 100;
    private const int MaxPages = 200;

    /// <summary>Per-call options of a write: the SDK must never resend it.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenValidUntil;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider time,
        IMemoryCache cache, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _cache = cache;
        _logger = logger;
    }

    public string SiteId => _settings.SiteId!;

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    /// <summary>A token that cancels after <see cref="CallBudget"/> or when the caller disconnects.</summary>
    public CancellationTokenSource StartBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    // ---------------------------------------------------------------- calls

    /// <summary>A read: the SDK may resend it, and a refused token is replaced once.</summary>
    public Task<T> Read<T>(Func<MindbodyPublicApiClient, string, CancellationToken, Task<T>> call, CancellationToken ct) =>
        Execute(call, isWrite: false, ct);

    /// <summary>
    /// A write (pass <see cref="WriteOptions"/> to the SDK call): a connection failure after the request left is an
    /// unknown outcome, surfaced as <see cref="StudioUnknownOutcomeException"/> for the caller to settle by re-reading.
    /// </summary>
    public Task<T> Write<T>(Func<MindbodyPublicApiClient, string, CancellationToken, Task<T>> call, CancellationToken ct) =>
        Execute(call, isWrite: true, ct);

    private async Task<T> Execute<T>(Func<MindbodyPublicApiClient, string, CancellationToken, Task<T>> call, bool isWrite, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(_client, token, ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // The staff token was refused (revoked or expired early). Nothing was executed: re-issue once.
                _logger.LogWarning("Mindbody refused the staff token on {Path}; issuing a new one", ex.RequestUri?.AbsolutePath);
                await InvalidateTokenAsync(token);
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
            {
                throw Translate(ex, isWrite);
            }
        }
    }

    private StudioException Translate(Exception ex, bool isWrite)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, ReadReason(api.Error), api, api.RequestUri?.AbsolutePath);
            case ApiException<IssueTokenError> issue:
                _logger.LogError("Mindbody refused the service account credentials ({Status})", (int)issue.StatusCode);
                return new StudioException(502, "The studio service is unavailable.", ex);
            case ResponseDeserializationException de:
                _logger.LogError(de, "Unreadable Mindbody response ({Status})", (int)de.StatusCode);
                // An unreadable answer to a write is an unknown outcome; to anything else it is just a bad gateway.
                return isWrite && (int)de.StatusCode is >= 200 and < 300
                    ? new StudioUnknownOutcomeException("The studio service sent an unreadable answer.", ex)
                    : FromStatus(de.StatusCode, null, ex, null);
            case SdkTimeoutException or SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody did not answer");
                return isWrite
                    ? new StudioUnknownOutcomeException("The studio service did not answer in time.", ex)
                    : new StudioException(504, "The studio service did not answer in time.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are not usable");
                return new StudioException(502, "The studio service is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(502, "The studio service is unavailable.", ex);
        }
    }

    private StudioException FromStatus(HttpStatusCode status, ProviderReason? reason, Exception inner, string? path)
    {
        var code = (int)status;
        _logger.LogWarning("Mindbody answered {Status} on {Path}: {Code}", code, path, reason?.Code);
        var text = string.IsNullOrWhiteSpace(reason?.Message) ? "The studio could not accept the request." : reason!.Message!;
        return code switch
        {
            400 => new StudioException(400, text, inner),
            404 => new StudioException(404, text, inner),
            409 => new StudioException(409, text, inner),
            // Our own credentials or quota: the caller did nothing wrong and cannot fix it.
            401 or 403 => new StudioException(502, "The studio service is unavailable.", inner),
            429 => new StudioException(503, "The studio service is busy, try again shortly.", inner),
            >= 400 and < 500 => new StudioException(422, text, inner),
            _ => new StudioException(502, "The studio service is unavailable.", inner),
        };
    }

    public sealed record ProviderReason(string? Code, string? Message);

    private static ProviderReason? ReadReason(RawError raw)
    {
        try
        {
            var model = raw.ReadAsJson<ApiErrorResponseModel>();
            return model?.Error is null ? null : new ProviderReason(model.Error.Code, model.Error.Message);
        }
        catch (Exception)
        {
            return null; // not JSON (a gateway page): no reason to show
        }
    }

    /// <summary>The provider's own error code of a failed call, or null.</summary>
    public static string? ErrorCode(StudioException ex) =>
        ex.InnerException is ApiException<RawError> api ? ReadReason(api.Error)?.Code : null;

    // ---------------------------------------------------------------- staff token

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (TokenIsFresh()) return _token!;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (TokenIsFresh()) return _token!;
            IssueResponse issued;
            try
            {
                issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Translate(ex, isWrite: false);
            }

            if (string.IsNullOrEmpty(issued.AccessToken))
                throw new StudioException(502, "The studio service is unavailable.");
            _token = issued.AccessToken;
            _tokenValidUntil = issued.Expires ?? _time.GetUtcNow().Add(TokenFallbackLifetime);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private bool TokenIsFresh() => _token is not null && _time.GetUtcNow() < _tokenValidUntil - TokenSkew;

    private async Task InvalidateTokenAsync(string refused)
    {
        await _tokenLock.WaitAsync();
        try
        {
            if (_token == refused) _token = null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    // ---------------------------------------------------------------- paging

    /// <summary>Walks every page of a Limit/Offset read. Throws rather than return a truncated set.</summary>
    public async Task<List<T>> ReadAll<T>(Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetchPage)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetchPage(page * PageSize, PageSize);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            if (count == 0 || count < PageSize) return all;
            if (total is int t && all.Count >= t) return all;
        }
        throw new StudioException(422, "That request covers too many results; narrow it.");
    }

    // ---------------------------------------------------------------- site data (cached with a TTL)

    private async Task<T> Cached<T>(string key, TimeSpan ttl, Func<Task<T>> load) where T : class
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        await _cacheLock.WaitAsync();
        try
        {
            if (_cache.TryGetValue(key, out hit) && hit is not null) return hit;
            var value = await load();
            _cache.Set(key, value, ttl);
            return value;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    /// <summary>The studio's time zone. Mindbody sends class and session times as site-local wall clock without an offset.</summary>
    public Task<TimeZoneInfo> GetSiteZone(CancellationToken ct) => Cached("studio:zone", SiteTtl, async () =>
    {
        var sites = await Read((c, auth, t) => c.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = auth, RequestSiteIds = [int.Parse(SiteId)] },
            new RequestOptions { Headers = [new HeaderParam("siteId", SiteId)] }, t), ct);
        var id = sites.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(502, "The studio's time zone is not available.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError("Unknown studio time zone {Zone}", id);
            throw new StudioException(502, "The studio's time zone is not available.", ex);
        }
    });

    public Task<IReadOnlyList<Location>> GetLocations(CancellationToken ct) => Cached<IReadOnlyList<Location>>("studio:locations", ReferenceTtl, async () =>
        await ReadAll(async (offset, limit) =>
        {
            var r = await Read((c, auth, t) => c.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = SiteId, Authorization = auth, RequestLimit = limit, RequestOffset = offset }, null, t), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }));

    /// <summary>Session types the studio offers online.</summary>
    public Task<IReadOnlyList<SessionType>> GetSessionTypes(CancellationToken ct) => Cached<IReadOnlyList<SessionType>>("studio:sessiontypes", ReferenceTtl, async () =>
        await ReadAll(async (offset, limit) =>
        {
            var r = await Read((c, auth, t) => c.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = SiteId, Authorization = auth, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset }, null, t), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }));

    public Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct) => Cached<IReadOnlyList<string>>("studio:referrals", ReferenceTtl, async () =>
    {
        var r = await Read((c, auth, t) => c.ClientApi.GetClientReferralTypes(new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
        { SiteId = SiteId, Authorization = auth }, null, t), ct);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
    });
}
