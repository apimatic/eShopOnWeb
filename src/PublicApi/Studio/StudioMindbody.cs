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
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place the Mindbody SDK is reached from: staff token (re-issued before it expires, so the
/// process can run for weeks), cached site facts, the site clock, and translation of SDK failures.
/// </summary>
public class StudioMindbody
{
    /// <summary>Total time one endpoint call may take (all SDK calls and claim waits share it).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TokenMargin = TimeSpan.FromHours(2);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyOptions _options;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioMindbody> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenRefreshAt;

    public StudioMindbody(MindbodyPublicApiClient client, IOptions<MindbodyOptions> options, IMemoryCache cache,
        TimeProvider time, ILogger<StudioMindbody> logger)
    {
        _client = client;
        _options = options.Value;
        _cache = cache;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _options.SiteId!;
    public int SiteIdNumber => int.Parse(_options.SiteId!);
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public static CancellationTokenSource NewBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ---- staff token -------------------------------------------------------------------------

    public async Task<string> TokenAsync(CancellationToken ct, bool forceRenew = false)
    {
        if (!forceRenew && _token is not null && _time.GetUtcNow() < _tokenRefreshAt) return _token;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!forceRenew && _token is not null && _time.GetUtcNow() < _tokenRefreshAt) return _token;
            var issued = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
            {
                SiteId = SiteId,
                Body = new IssueRequest { Username = _options.Username, Password = _options.Password },
            }, cancellationToken: ct);
            if (string.IsNullOrWhiteSpace(issued.AccessToken))
                throw new StudioException(503, "studio service refused to issue a staff token");
            var now = _time.GetUtcNow();
            var expires = issued.Expires ?? now.AddHours(1);
            var life = expires - now;
            var margin = life > TokenMargin * 2 ? TokenMargin : life / 4;
            _token = issued.AccessToken;
            _tokenRefreshAt = expires - margin;
            return _token;
        }
        finally { _tokenLock.Release(); }
    }

    /// <summary>
    /// Runs an SDK call with the staff token. A 401 means the token was rejected (and nothing was done):
    /// re-issue it and run the call once more. Failures are NOT translated here (see <see cref="Translate"/>).
    /// </summary>
    public async Task<T> CallRawAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await TokenAsync(ct);
        try { return await call(token, ct); }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            _logger.LogWarning("Mindbody rejected the staff token (401); issuing a new one");
            token = await TokenAsync(ct, forceRenew: true);
            return await call(token, ct);
        }
    }

    /// <summary>For reads: runs the call and turns every failure into a <see cref="StudioException"/>.</summary>
    public async Task<T> ReadAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try { return await CallRawAsync(call, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
        {
            throw Translate(ex);
        }
    }

    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException api:
                var (code, message) = ReadError(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody refused a call: HTTP {Status}, code {Code}", status, code);
                if (api is ResponseDeserializationException)
                    return new StudioException(502, "the studio service answered something this app could not read", ex);
                if (status is 401 or 403)
                    return new StudioException(503, "the studio service is not available to this app right now", ex);
                if (status == 429 || status >= 500)
                    return new StudioException(503, "the studio service is busy, try again shortly", ex);
                return new StudioException(422, string.IsNullOrWhiteSpace(message) ? "the studio refused the request" : message!, ex);
            case SdkTimeoutException:
                return new StudioException(504, "the studio service did not answer in time", ex);
            case SdkConnectionException:
                return new StudioException(503, "the studio service could not be reached", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials could not be applied");
                return new StudioException(503, "the studio service is not available to this app right now", ex);
            default:
                _logger.LogError(ex, "Unexpected failure talking to Mindbody");
                return new StudioException(502, "the studio service failed unexpectedly", ex);
        }
    }

    /// <summary>True when a write may have been carried out although no answer came back.</summary>
    /// <remarks>
    /// An unreadable 2xx answer counts too: the studio did act (the sandbox answers cancels with a date-time the
    /// SDK cannot parse) but its result is unknown, so the outcome is settled by reading it back.
    /// </remarks>
    public static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException || ex is OperationCanceledException
        || (ex is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices });

    private static (string? Code, string? Message) ReadError(ApiException api)
    {
        try
        {
            if (api is ApiException<IssueTokenError> t && t.Error.TryGetApiErrorResponseModel(out var m))
                return (m.Error?.Code, m.Error?.Message);
            if (api is ApiException<RawError> raw)
            {
                var m2 = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                return (m2?.Error?.Code, m2?.Error?.Message);
            }
        }
        catch (System.Text.Json.JsonException) { }
        return (null, null);
    }

    // ---- cached site facts ---------------------------------------------------------------------

    private async Task<T> CachedAsync<T>(string key, Func<CancellationToken, Task<T>> load, CancellationToken ct)
    {
        var k = SiteId + ":" + key;
        if (_cache.TryGetValue<T>(k, out var hit) && hit is not null) return hit;
        var value = await load(ct);
        _cache.Set(k, value, CacheTtl);
        return value;
    }

    public Task<TimeZoneInfo> ZoneAsync(CancellationToken ct) => CachedAsync("zone", async c =>
    {
        // GetSites for one site is answered without a user token (a site-bound token is refused there), so the
        // empty authorization header the request would carry is removed.
        GetSitesResponse sites;
        try
        {
            sites = await _client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest { RequestSiteIds = [SiteIdNumber] },
                new MindbodyPublicApi.Core.RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null)] },
                c);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
        {
            throw Translate(ex);
        }
        var id = sites.Sites?.FirstOrDefault(s => s.Id == SiteIdNumber)?.TimeZone ?? sites.Sites?.FirstOrDefault()?.TimeZone;
        return ResolveZone(id) ?? throw new StudioException(503, "the studio's time zone is unknown");
    }, ct);

    public static TimeZoneInfo? ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && win is not null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception) { }
        }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana is not null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception) { }
        }
        return null;
    }

    public Task<IReadOnlyList<Location>> LocationsAsync(CancellationToken ct) => CachedAsync<IReadOnlyList<Location>>("locations", async c =>
    {
        var all = new List<Location>();
        for (var offset = 0; offset < 1000; offset += 100)
        {
            var o = offset;
            var r = await ReadAsync((tok, t) => _client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
            {
                SiteId = SiteId, Authorization = tok, RequestLimit = 100, RequestOffset = o,
            }, cancellationToken: t), c);
            all.AddRange(r.Locations ?? []);
            if ((r.Locations?.Count ?? 0) < 100) return all;
        }
        throw new StudioException(503, "the studio has too many locations to validate against");
    }, ct);

    public Task<IReadOnlyList<SessionType>> SessionTypesAsync(CancellationToken ct) => CachedAsync<IReadOnlyList<SessionType>>("sessiontypes", async c =>
    {
        var all = new List<SessionType>();
        for (var offset = 0; offset < 2000; offset += 100)
        {
            var o = offset;
            var r = await ReadAsync((tok, t) => _client.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = SiteId, Authorization = tok, RequestOnlineOnly = true, RequestLimit = 100, RequestOffset = o,
            }, cancellationToken: t), c);
            all.AddRange(r.SessionTypes ?? []);
            if ((r.SessionTypes?.Count ?? 0) < 100) return all;
        }
        throw new StudioException(503, "the studio has too many session types to validate against");
    }, ct);

    public Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct) => CachedAsync<IReadOnlyList<string>>("referrals", async c =>
    {
        var r = await ReadAsync((tok, t) => _client.ClientApi.GetClientReferralTypes(new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
        {
            SiteId = SiteId, Authorization = tok,
        }, cancellationToken: t), c);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
    }, ct);

    public Task<IReadOnlyList<string>> RequiredFieldsAsync(CancellationToken ct) => CachedAsync<IReadOnlyList<string>>("required", async c =>
    {
        var r = await ReadAsync((tok, t) => _client.ClientApi.GetRequiredClientFields(new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest
        {
            SiteId = SiteId, Authorization = tok,
        }, cancellationToken: t), c);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
    }, ct);

    // ---- time ----------------------------------------------------------------------------------
    // The SDK labels every offset-less time from Mindbody as UTC; for the fields we use the wall clock
    // is the studio's local time (observed against the sandbox). These helpers re-label it.

    /// <summary>The wall clock the API sent (labelled UTC by the SDK) as an instant in the studio's zone.</summary>
    public static DateTimeOffset FromSiteWallClock(DateTimeOffset sdkValue, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(sdkValue.DateTime, DateTimeKind.Unspecified);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max()
            : zone.IsInvalidTime(wall) ? zone.BaseUtcOffset
            : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>
    /// An instant as the studio-local wall clock, labelled UTC. The SDK writes a DateTimeOffset as UTC and
    /// Mindbody reads the wall clock of a booking time as studio-local (observed against the sandbox:
    /// sending the true UTC instant was refused with InvalidBookingTime).
    /// </summary>
    public static DateTimeOffset ToSiteWallClockLabelledUtc(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return new DateTimeOffset(DateTime.SpecifyKind(local.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);
    }

    /// <summary>
    /// A calendar date as a request value. The SDK writes it as a UTC instant and Mindbody reads it in the
    /// studio's zone, so the value is the studio's local midnight of that date.
    /// </summary>
    public static DateTimeOffset DateParam(DateOnly d, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(d.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(wall) ? zone.BaseUtcOffset : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    /// <summary>ISO-8601 date-time with the UTC offset, whole seconds.</summary>
    public static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
