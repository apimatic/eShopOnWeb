using System;
using System.Globalization;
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
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to Mindbody: it owns the staff user token, the total deadline of a request, the
/// translation of provider failures into <see cref="StudioException"/>, and the site time zone.
/// </summary>
public class StudioGateway
{
    /// <summary>Total budget of one inbound request, enforced on every SDK call of the handler.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);
    /// <summary>Budget of the re-read that settles an unknown write outcome (it outlives the request deadline).</summary>
    public static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ZoneCacheTtl = TimeSpan.FromHours(6);

    private readonly MindbodySettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public StudioGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, IMemoryCache cache,
        ILogger<StudioGateway> logger)
    {
        Client = client;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    /// <summary>The configured site id; set on every request record (the SDK default is a placeholder).</summary>
    public string SiteId => _settings.SiteId!;

    /// <summary>Per-call options for writes: the SDK must not resend a write; the application owns retries.</summary>
    public static RequestOptions NoRetry { get; } = new() { MaxRetries = 0 };

    public static CancellationTokenSource StartDeadline(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        return cts;
    }

    /// <summary>A token for the re-read that settles an unknown outcome; independent of the request deadline.</summary>
    public static CancellationTokenSource StartReconcile() => new(ReconcileBudget);

    // ---- staff token ----

    private async Task<string> GetTokenAsync(CancellationToken ct, string? rejected = null)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_token != null && rejected != _token && _tokenExpires - now > TokenRefreshMargin)
            {
                return _token;
            }

            try
            {
                var response = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(response.AccessToken))
                {
                    throw new StudioException(502, "The studio is unavailable (staff sign-in returned no token).");
                }

                _token = response.AccessToken;
                // Re-issue (rather than renew) near expiry: renewal is capped, issuing is not.
                _tokenExpires = response.Expires ?? now.AddHours(1);
                return _token;
            }
            catch (ApiException ex)
            {
                _token = null;
                _logger.LogError("Mindbody staff token could not be issued: HTTP {Status}", (int)ex.StatusCode);
                throw new StudioException(502, "The studio is unavailable (staff sign-in failed).", ex);
            }
            catch (SdkException ex) when (ex is not ApiException)
            {
                _token = null;
                _logger.LogError(ex, "Mindbody staff token could not be issued");
                throw new StudioException(503, "The studio is unavailable (staff sign-in could not be completed).", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    // ---- calls ----

    /// <summary>Runs a read with the staff token. A rejected token is replaced once.</summary>
    public Task<T> ReadAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
        => RunAsync(call, write: false, ct);

    /// <summary>
    /// Runs a write with the staff token. A connection failure or an unreadable reply leaves the outcome unknown and
    /// surfaces as <see cref="StudioUnknownOutcomeException"/>, which the caller settles in its own catch.
    /// </summary>
    public Task<T> WriteAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
        => RunAsync(call, write: true, ct);

    private async Task<T> RunAsync<T>(Func<string, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        string? rejected = null;
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct, rejected);
            try
            {
                return await call(token, ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // 401: nothing was processed; get a fresh token and send once more.
                rejected = token;
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.ReadAsString(), ex);
            }
            catch (ResponseDeserializationException ex)
            {
                if ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
                {
                    if (write)
                    {
                        throw new StudioUnknownOutcomeException("The studio's reply could not be read.", ex);
                    }
                    throw new StudioException(502, "The studio returned a reply that could not be processed.", ex);
                }
                throw Translate(ex.StatusCode, null, ex);
            }
            catch (SdkTimeoutException ex)
            {
                if (write)
                {
                    throw new StudioUnknownOutcomeException("The studio did not answer in time.", ex);
                }
                throw new StudioException(504, "The studio did not answer in time.", ex);
            }
            catch (SdkConnectionException ex)
            {
                if (write)
                {
                    throw new StudioUnknownOutcomeException("The studio could not be reached.", ex);
                }
                throw new StudioException(502, "The studio could not be reached.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Mindbody credentials are missing or unusable");
                throw new StudioException(502, "The studio is unavailable.", ex);
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                // our own deadline (or the caller going away) ended the call
                if (write)
                {
                    throw new StudioUnknownOutcomeException("The request ran out of time.", ex);
                }
                throw new StudioException(504, "The request ran out of time.", ex);
            }
        }
    }

    /// <summary>Provider failure to a caller-facing status: the caller's own faults stay 4xx; ours become 5xx.</summary>
    private StudioException Translate(HttpStatusCode status, string? body, Exception inner)
    {
        var (code, message) = ReadError(body);
        _logger.LogWarning("Mindbody answered HTTP {Status} code {Code}", (int)status, code);
        var s = (int)status;
        if (s is 401 or 403)
        {
            return new StudioException(502, "The studio is unavailable.", inner);
        }
        if (s == 429)
        {
            return new StudioException(503, "The studio is busy, try again shortly.", inner);
        }
        if (s >= 400 && s < 500)
        {
            return new StudioException(s, message ?? "The studio refused the request.", inner);
        }
        return new StudioException(502, "The studio failed to process the request.", inner);
    }

    private static (string? Code, string? Message) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var message = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                var code = err.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                return (code, message);
            }
        }
        catch (JsonException)
        {
            // not JSON (a gateway page): no detail
        }
        return (null, null);
    }

    // ---- time ----

    /// <summary>The studio's time zone, from the site record; cached with a bounded lifetime.</summary>
    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:zone", out TimeZoneInfo? cached) && cached != null)
        {
            return cached;
        }

        var siteId = int.Parse(SiteId, CultureInfo.InvariantCulture);
        var response = await ReadAsync((token, c) => Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = [siteId],
        }, // this record has no SiteId member, but the studio rejects the call without the header
        requestOptions: new RequestOptions { Headers = [new HeaderParam("SiteId", SiteId)] },
        cancellationToken: c), ct);

        var id = response.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new StudioException(502, "The studio did not report its time zone.");
        }

        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(502, "The studio's time zone is not recognised.", ex);
        }

        _cache.Set("studio:zone", zone, ZoneCacheTtl);
        return zone;
    }

    /// <summary>
    /// Mindbody answers class and availability times as studio wall-clock text without an offset; the SDK reads that
    /// text as UTC, so the wall clock is the DateTime part. Re-attach the studio's real offset for that moment.
    /// </summary>
    public static DateTimeOffset FromSiteWallClock(DateTimeOffset parsed, TimeZoneInfo zone)
        => LocalToOffset(DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified), zone);

    public static DateTimeOffset LocalToOffset(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1); // spring-forward gap: the first valid moment after it
        }
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>ISO-8601 date-time with the studio's UTC offset, the form the app receives.</summary>
    public static string Iso(DateTimeOffset value)
        => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
