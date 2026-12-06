using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to the Mindbody SDK: it owns the staff token (issued from the configured
/// user name and password, re-issued before it expires), the total time budget, the reference-data cache,
/// and the translation of every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan TokenSafetyMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, object Value)> _cache = new();

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<MindbodyGateway> logger, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId;

    /// <summary>Runs <paramref name="work"/> inside the overall request budget.</summary>
    public static async Task<T> WithBudget<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time. Please try again.");
        }
    }

    // ---- token -------------------------------------------------------------------------------

    private async Task<string> GetTokenAsync(string? rejected, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var stillGood = _token is not null
                && _time.GetUtcNow() < _tokenExpires - TokenSafetyMargin
                && _token != rejected;
            if (stillGood) return _token!;

            IssueResponse issued;
            try
            {
                issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);
            }
            catch (ApiException<IssueTokenError> ex)
            {
                _logger.LogError("Mindbody refused to issue a staff token (HTTP {Status}). Check the Mindbody settings.", (int)ex.StatusCode);
                throw new StudioException(502, "The studio service is not available right now.");
            }
            catch (SdkException ex)
            {
                throw Translate(ex, write: false);
            }

            if (string.IsNullOrEmpty(issued.AccessToken))
            {
                throw new StudioException(502, "The studio service is not available right now.");
            }
            _token = issued.AccessToken;
            _tokenExpires = issued.Expires ?? _time.GetUtcNow().AddHours(1);
            _logger.LogInformation("Mindbody staff token issued, expires {Expires:u}", _tokenExpires);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    // ---- calls -------------------------------------------------------------------------------

    /// <summary>
    /// A call that needs the staff token. A 401 re-issues the token once.
    /// <paramref name="successWhenUnreadable"/>: for a write whose answer is not used, a 2xx whose body the SDK cannot
    /// read still means the studio did it (the status says so), so it is a success rather than an unknown outcome.
    /// </summary>
    public async Task<T> Call<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct, bool write = false, bool successWhenUnreadable = false)
    {
        async Task<T> Attempt(string token)
        {
            try
            {
                return await call(token, ct);
            }
            catch (ResponseDeserializationException ex) when (successWhenUnreadable && (int)ex.StatusCode is >= 200 and < 300)
            {
                _logger.LogInformation("Mindbody accepted the request (HTTP {Status}); its answer was not read", (int)ex.StatusCode);
                return default!;
            }
        }

        var token = await GetTokenAsync(null, ct);
        try
        {
            return await Attempt(token);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            // Not processed (401): safe to send again with a fresh token, for writes too.
            var fresh = await GetTokenAsync(token, ct);
            try
            {
                return await Attempt(fresh);
            }
            catch (SdkException second)
            {
                throw Translate(second, write);
            }
        }
        catch (SdkException ex)
        {
            throw Translate(ex, write);
        }
    }

    /// <summary>A call that needs no token.</summary>
    public async Task<T> CallAnonymous<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call(ct);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, write: false);
        }
    }

    /// <summary>Maps an SDK failure to what the caller should see. Never leaks SDK type names or URLs.</summary>
    public StudioException Translate(SdkException ex, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                {
                    var (code, message) = ReadError(api.Error);
                    _logger.LogWarning("Mindbody answered {Status} code={Code} ({Method})", (int)api.StatusCode, code, api.Method);
                    var status = (int)api.StatusCode;
                    if (status is 401 or 403)
                        return new StudioException(502, "The studio service is not available right now.", ex);
                    if (status == 429)
                        return new StudioException(503, "The studio service is busy. Please try again shortly.", ex);
                    if (status >= 500)
                        return new StudioException(502, "The studio service is not available right now.", ex);
                    return new StudioException(status == 404 ? 404 : 422, message ?? "The studio refused the request.", ex);
                }
            case ResponseDeserializationException de:
                _logger.LogWarning("Mindbody returned an unreadable body (HTTP {Status})", (int)de.StatusCode);
                if (write && (int)de.StatusCode is >= 200 and < 300)
                    return new StudioUnknownOutcomeException("The studio's answer could not be read.", ex);
                return new StudioException(502, "The studio service returned an answer that could not be processed.", ex);
            case SdkTimeoutException:
                _logger.LogWarning("Mindbody did not answer in time");
                return write
                    ? new StudioUnknownOutcomeException("The studio did not answer in time.", ex)
                    : new StudioException(504, "The studio did not answer in time. Please try again.", ex);
            case SdkConnectionException:
                _logger.LogWarning("Mindbody could not be reached");
                return write
                    ? new StudioUnknownOutcomeException("The studio could not be reached.", ex)
                    : new StudioException(502, "The studio service is not reachable right now.", ex);
            case AuthSchemeException:
                _logger.LogError("Mindbody credentials are not usable (Mindbody:ApiKey)");
                return new StudioException(502, "The studio service is not available right now.", ex);
            default:
                _logger.LogError(ex, "Unexpected Mindbody SDK failure");
                return new StudioException(502, "The studio service is not available right now.", ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var model = raw.ReadAsJson<ApiErrorResponseModel>();
            return (model?.Error?.Code, model?.Error?.Message);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    // ---- reference data (cached; the app runs for weeks) ------------------------------------

    private async Task<T> Cached<T>(string key, Func<CancellationToken, Task<T>> load, CancellationToken ct) where T : class
    {
        if (_cache.TryGetValue(key, out var hit) && _time.GetUtcNow() - hit.At < ReferenceTtl)
            return (T)hit.Value;

        await _cacheLock.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out hit) && _time.GetUtcNow() - hit.At < ReferenceTtl)
                return (T)hit.Value;
            var value = await load(ct);
            _cache[key] = (_time.GetUtcNow(), value);
            return value;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public Task<TimeZoneInfo> GetSiteTimeZoneAsync(CancellationToken ct) => Cached("tz", async c =>
    {
        // For the studio's own site, GetSites answers only when no user token is sent.
        var sites = await CallAnonymous(t => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            RequestSiteIds = [int.Parse(_settings.SiteId, System.Globalization.CultureInfo.InvariantCulture)],
        }, new MindbodyPublicApi.Core.RequestOptions
        {
            // The request record defaults Authorization to "", which is not a valid header value: remove it.
            Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null)],
        }, t), c);
        var id = sites.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(502, "The studio's time zone is not available.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError("Unknown studio time zone id {TimeZone}", id);
            throw new StudioException(502, "The studio's time zone is not available.", ex);
        }
    }, ct);

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) => Cached<IReadOnlyList<Location>>("locations", async c =>
    {
        var all = new List<Location>();
        var offset = 0;
        for (var page = 0; page < 10; page++)
        {
            var o = offset;
            var r = await Call((tok, t) => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _settings.SiteId, Authorization = tok, RequestLimit = 100, RequestOffset = o,
            }, cancellationToken: t), c);
            var items = r.Locations ?? [];
            all.AddRange(items);
            offset += items.Count;
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) break;
        }
        return all;
    }, ct);

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) => Cached<IReadOnlyList<SessionType>>("sessiontypes", async c =>
    {
        var all = new List<SessionType>();
        var offset = 0;
        for (var page = 0; page < 10; page++)
        {
            var o = offset;
            var r = await Call((tok, t) => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _settings.SiteId, Authorization = tok, RequestOnlineOnly = true, RequestLimit = 100, RequestOffset = o,
            }, cancellationToken: t), c);
            var items = r.SessionTypes ?? [];
            all.AddRange(items);
            offset += items.Count;
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) break;
        }
        return all;
    }, ct);

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) => Cached<IReadOnlyList<string>>("referrals", async c =>
    {
        var r = await Call((tok, t) => _client.ClientApi.GetClientReferralTypes(new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
        {
            SiteId = _settings.SiteId, Authorization = tok, RequestIncludeInactive = false,
        }, cancellationToken: t), c);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
    }, ct);

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) => Cached<IReadOnlyList<string>>("requiredfields", async c =>
    {
        var r = await Call((tok, t) => _client.ClientApi.GetRequiredClientFields(new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest
        {
            SiteId = _settings.SiteId, Authorization = tok,
        }, cancellationToken: t), c);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
    }, ct);

    // ---- time helpers -----------------------------------------------------------------------

    /// <summary>
    /// Mindbody's list endpoints send wall-clock times of the studio with no offset, and the SDK parses them
    /// with whatever offset it assumes. Keep the wall clock and attach the studio's real offset.
    /// </summary>
    public static DateTimeOffset FromSiteWallClock(DateTimeOffset parsed, TimeZoneInfo siteZone) => FromSiteWallClock(parsed.DateTime, siteZone);

    public static DateTimeOffset FromSiteWallClock(DateTime wall, TimeZoneInfo siteZone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (siteZone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, siteZone.GetUtcOffset(wall));
    }

    /// <summary>The SDK writes every date as UTC and Mindbody compares only the date part: noon UTC keeps the calendar day.</summary>
    public static DateTimeOffset DateOnlyForQuery(DateOnly day) =>
        new(day.Year, day.Month, day.Day, 12, 0, 0, TimeSpan.Zero);
}
