using System;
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
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What every Mindbody request record needs: the site and the staff user token.</summary>
public readonly record struct MbCtx(string SiteId, string Token);

/// <summary>
/// The one place the app talks to Mindbody through the SDK: holds the staff user token (24 h lifetime, reissued
/// before it expires and once after a 401/403), bounds every call, and turns SDK failures into
/// <see cref="StudioException"/> (or <see cref="MindbodyOutcomeUnknownException"/> for a write that may have landed).
/// </summary>
public class MindbodyGateway
{
    public const string HTTP_CLIENT_NAME = "MindbodyStudio";
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan TokenSkew = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = TimeProvider.System;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.CurrentValue.SiteId!.Trim();

    /// <summary>Builds the SDK client from the <c>Mindbody:</c> settings (credentials are read per request).</summary>
    public static MindbodyPublicApiClient CreateClient(HttpClient http, IOptionsMonitor<MindbodySettings> settings,
        ILoggerFactory loggerFactory)
    {
        var options = new MindbodyPublicApiClientOptions
        {
            ApiKeyProvider = _ => new ValueTask<string?>(settings.CurrentValue.ApiKey),
            Timeout = AttemptTimeout,
            Retry = new RetryOptions { MaxRetries = 1 },
            // Explicit factory, request bodies never logged (they carry personal data and the staff password).
            Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false },
        };
        var baseUrl = settings.CurrentValue.BaseUrl;
        if (!string.IsNullOrWhiteSpace(baseUrl))
            options.Server.Default.Production.BaseUrl = baseUrl;
        return new MindbodyPublicApiClient(http, options);
    }

    /// <summary>A token that cancels when the caller goes away or the whole-request budget is spent.</summary>
    public static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    public Task<T> ReadAsync<T>(Func<MbCtx, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(call, write: false, ct);

    public Task<T> WriteAsync<T>(Func<MbCtx, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(call, write: true, ct);

    private async Task<T> RunAsync<T>(Func<MbCtx, RequestOptions, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        // Writes are never resent by the SDK: the app owns retries (claims + reconciliation).
        var requestOptions = new RequestOptions { Timeout = AttemptTimeout, MaxRetries = write ? 0 : 1 };
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(new MbCtx(SiteId, token), requestOptions, ct);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && (int)ex.StatusCode is 401 or 403)
            {
                // The staff token may have expired or been revoked: drop it and reissue once. A refused
                // request was not processed, so repeating it is safe.
                _logger.LogWarning("Mindbody answered {Status}; reissuing the staff token once", (int)ex.StatusCode);
                await InvalidateAsync(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Translate(ex, write);
            }
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (TryCachedToken(out var cached)) return cached!;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (TryCachedToken(out cached)) return cached!;
            var settings = _settings.CurrentValue;
            IssueResponse response;
            try
            {
                response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new IssueRequest { Username = settings.Username, Password = settings.Password },
                }, new RequestOptions { Timeout = AttemptTimeout, MaxRetries = 1 }, ct);
            }
            catch (ApiException ex) when (ex is not ResponseDeserializationException && (int)ex.StatusCode is >= 400 and < 500 and not 429)
            {
                // Our own credentials were refused: a deployment fault, not something the caller can fix.
                _logger.LogError("Mindbody refused the configured staff credentials ({Status})", (int)ex.StatusCode);
                throw StudioException.Unavailable("The studio is not available right now.", ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(ex, write: false);
            }

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw StudioException.Unavailable("The studio is not available right now.");
            _token = response.AccessToken;
            _tokenExpires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private bool TryCachedToken(out string? token)
    {
        token = _token;
        return token != null && _time.GetUtcNow() < _tokenExpires - TokenSkew;
    }

    private async Task InvalidateAsync(string usedToken)
    {
        await _tokenLock.WaitAsync();
        try
        {
            if (_token == usedToken) _token = null;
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
            case StudioException or MindbodyOutcomeUnknownException:
                return ex;
            case ApiException<RawError> api:
                {
                    var status = (int)api.StatusCode;
                    var (code, message) = ReadError(api.Error);
                    _logger.LogWarning("Mindbody refused a call: status {Status}, code {Code}", status, code);
                    if (write && status >= 500) return new MindbodyOutcomeUnknownException(ex);
                    return MapStatus(status, message, ex);
                }
            case ResponseDeserializationException de:
                {
                    var status = (int)de.StatusCode;
                    _logger.LogWarning("Mindbody returned an unreadable body (status {Status})", status);
                    if (status is >= 200 and < 300)
                        return write
                            ? new MindbodyOutcomeUnknownException(ex)
                            : StudioException.Unavailable("The studio returned an answer that could not be read.", ex);
                    return MapStatus(status, null, ex);
                }
            case SdkTimeoutException:
                return write
                    ? new MindbodyOutcomeUnknownException(ex)
                    : new StudioException(504, "The studio did not answer in time.", 5, ex);
            case SdkConnectionException:
                return write
                    ? new MindbodyOutcomeUnknownException(ex)
                    : StudioException.Unavailable("The studio is not reachable right now.", ex);
            case AuthSchemeException:
                _logger.LogError("The Mindbody API key is not available");
                return StudioException.Unavailable("The studio is not available right now.", ex);
            default:
                _logger.LogError(ex, "Unexpected error calling Mindbody");
                return StudioException.Unavailable("The studio is not available right now.", ex);
        }
    }

    private static StudioException MapStatus(int status, string? message, Exception inner)
    {
        // Our credentials, our quota or the provider failing are not the caller's fault.
        if (status is 401 or 403 or 429 || status >= 500)
            return StudioException.Unavailable("The studio is not available right now.", inner);
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio could not carry out the request." : message!;
        return status switch
        {
            404 => new StudioException(404, reason, null, inner),
            409 => new StudioException(409, reason, null, inner),
            _ => new StudioException(422, reason, null, inner),
        };
    }

    private static (string? Code, string? Message) ReadError(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (string.Equals(p.Name, "error", StringComparison.OrdinalIgnoreCase)
                        && p.Value.ValueKind == JsonValueKind.Object)
                    {
                        string? code = null, msg = null;
                        foreach (var q in p.Value.EnumerateObject())
                        {
                            if (q.Value.ValueKind != JsonValueKind.String) continue;
                            if (string.Equals(q.Name, "Code", StringComparison.OrdinalIgnoreCase)) code = q.Value.GetString();
                            if (string.Equals(q.Name, "Message", StringComparison.OrdinalIgnoreCase)) msg = q.Value.GetString();
                        }
                        return (code, msg);
                    }
        }
        catch (Exception)
        {
            // not JSON / not the expected shape: no detail
        }
        return (null, null);
    }
}
