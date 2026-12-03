using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to Mindbody: builds the SDK client once, keeps the staff token fresh,
/// reads credentials from configuration on every use (so rotation needs no restart) and turns every
/// SDK failure into either a <see cref="StudioException"/> (a status and a reason) or, for a write whose
/// outcome cannot be known, an <see cref="UnknownOutcomeException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    public const string HttpClientName = "mindbody";

    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan TokenSafetyMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(10);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly Dictionary<string, (DateTimeOffset Expires, object Value)> _cache = new();
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyPublicApiClient Client { get; }

    public MindbodyGateway(IHttpClientFactory httpClientFactory, IOptionsMonitor<MindbodySettings> settings,
        ILoggerFactory loggerFactory, ILogger<MindbodyGateway> logger)
    {
        _settings = settings;
        _logger = logger;

        var options = new MindbodyPublicApiClientOptions
        {
            // Read on every request, so a rotated key reaches the next call without a restart.
            ApiKeyProvider = _ => new ValueTask<string?>(_settings.CurrentValue.ApiKey),
            Timeout = AttemptTimeout,
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false },
        };
        var baseUrl = settings.CurrentValue.BaseUrl;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            options.Server.Default.Production.BaseUrl = baseUrl;
        }
        Client = new MindbodyPublicApiClient(httpClientFactory.CreateClient(HttpClientName), options);
    }

    public string SiteId => _settings.CurrentValue.SiteId!;

    public sealed record CallContext(string SiteId, string Token, RequestOptions? Options);

    /// <summary>A read: retried by the SDK (GET); a refused token is re-issued once.</summary>
    public Task<T> ReadAsync<T>(Func<CallContext, Task<T>> call, CancellationToken ct) => RunAsync(call, false, ct);

    /// <summary>A write: never resent by the SDK; an unknown outcome is reported as <see cref="UnknownOutcomeException"/>.</summary>
    public Task<T> WriteAsync<T>(Func<CallContext, Task<T>> call, CancellationToken ct) => RunAsync(call, true, ct);

    private async Task<T> RunAsync<T>(Func<CallContext, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(new CallContext(SiteId, token, write ? NoRetry : null));
            }
            catch (ApiException ex) when (attempt == 0 && ex is not ResponseDeserializationException
                                          && ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                // The token was refused, so nothing was processed. Drop it and try once more with a fresh one.
                _logger.LogWarning("Mindbody refused the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
                if (_token == token) _token = null;
            }
            catch (Exception ex) when (ex is not StudioException && ex is not UnknownOutcomeException)
            {
                throw Translate(ex, write);
            }
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var cached = _token;
        if (cached != null && now < _tokenExpires - TokenSafetyMargin) return cached;

        await _tokenLock.WaitAsync(ct);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_token != null && now < _tokenExpires - TokenSafetyMargin) return _token;

            var s = _settings.CurrentValue;
            try
            {
                var response = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, NoRetry, ct);
                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(502, "The studio service did not issue an access token.");
                _tokenExpires = response.Expires ?? now.AddHours(1);
                _token = response.AccessToken;
                _logger.LogInformation("Issued a new Mindbody staff token, valid until {Expires}", _tokenExpires);
                return _token;
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not issue a Mindbody staff token");
                throw ex switch
                {
                    SdkTimeoutException => new StudioException(504, "The studio service did not answer in time.", ex),
                    SdkConnectionException => new StudioException(503, "The studio service is unreachable.", ex),
                    _ => new StudioException(502, "The studio service is not available.", ex),
                };
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case OperationCanceledException:
                return ex;
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Mindbody answered {Status} with a body we could not read", (int)rde.StatusCode);
                if ((int)rde.StatusCode is >= 200 and < 300)
                {
                    return write
                        ? new UnknownOutcomeException("Mindbody answered but the answer could not be read.", ex)
                        : new StudioException(502, "The studio service returned an unreadable answer.", ex);
                }
                return MapStatus(rde.StatusCode, null, ex);
            case ApiException api:
            {
                string? message = null, code = null;
                if (api is ApiException<RawError> raw)
                {
                    (message, code) = ReadError(raw.Error);
                }
                _logger.LogWarning("Mindbody refused the call with {Status} {Code}: {Message}", (int)api.StatusCode, code, message);
                return MapStatus(api.StatusCode, message, ex);
            }
            case SdkTimeoutException:
                return write
                    ? new UnknownOutcomeException("The studio service did not answer in time.", ex)
                    : new StudioException(504, "The studio service did not answer in time.", ex);
            case SdkConnectionException:
                return write
                    ? new UnknownOutcomeException("The studio service connection failed.", ex)
                    : new StudioException(503, "The studio service is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing");
                return new StudioException(503, "The studio service is not configured.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(502, "The studio service failed unexpectedly.", ex);
        }
    }

    private static (string? Message, string? Code) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsBytes());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var m = err.TryGetProperty("Message", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() : null;
                var c = err.TryGetProperty("Code", out var ce) && ce.ValueKind == JsonValueKind.String ? ce.GetString() : null;
                return (m, c);
            }
        }
        catch (JsonException)
        {
            // not JSON (a gateway page, say): no detail available
        }
        return (null, null);
    }

    private static StudioException MapStatus(HttpStatusCode status, string? message, Exception inner)
    {
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio rejected the request." : message!;
        return (int)status switch
        {
            // our credentials or our quota: the shopper did nothing wrong
            401 or 403 => new StudioException(502, "The studio service is not available.", inner),
            429 => new StudioException(503, "The studio service is busy, try again shortly.", inner),
            400 or 404 or 409 or 422 => new StudioException((int)status, reason, inner),
            _ => new StudioException(502, "The studio service failed.", inner),
        };
    }

    // Reference data is cached with an expiry, so a host that runs for weeks still picks up changes.
    public async Task<T> CachedAsync<T>(string key, Func<CancellationToken, Task<T>> load, CancellationToken ct) where T : class
    {
        if (_cache.TryGetValue(key, out var hit) && hit.Expires > DateTimeOffset.UtcNow) return (T)hit.Value;
        await _cacheLock.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out hit) && hit.Expires > DateTimeOffset.UtcNow) return (T)hit.Value;
            var value = await load(ct);
            _cache[key] = (DateTimeOffset.UtcNow + ReferenceTtl, value);
            return value;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct) =>
        CachedAsync("zone", async c =>
        {
            // GetSites' request record has no SiteId member, yet the token is bound to the site: send the header ourselves.
            var sites = await ReadAsync(ctx => Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = ctx.Token,
                RequestSiteIds = new[] { int.Parse(SiteId) },
            }, new RequestOptions { Headers = new[] { new HeaderParam("SiteId", ctx.SiteId) } }, c), c);
            var id = sites.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(503, "The studio's time zone is not available.");
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError(ex, "Unknown studio time zone {Zone}", id);
                throw new StudioException(503, "The studio's time zone is not available.", ex);
            }
        }, ct);
}
