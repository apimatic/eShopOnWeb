using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What every Mindbody call needs: the site and a staff token.</summary>
public readonly record struct MindbodyAuth(string SiteId, string Token);

/// <summary>
/// The single door to the Mindbody SDK: staff token (re-issued before it expires, so the app can run for weeks),
/// and translation of every SDK failure into <see cref="StudioException"/> / <see cref="UnknownOutcomeException"/>.
/// </summary>
public class MindbodyGateway
{
    /// <summary>Everything one inbound request may spend on Mindbody, retries and token issue included.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(15);

    /// <summary>Writes are never resent by the SDK; the app owns every resend.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = TimeProvider.System;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>Runs one Mindbody call. A refused token (401) is re-issued once.</summary>
    public async Task<T> CallAsync<T>(Func<MindbodyAuth, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var auth = new MindbodyAuth(SiteId, await GetTokenAsync(ct));
            try
            {
                return await call(auth);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _logger.LogWarning("Mindbody refused the staff token (401); issuing a new one.");
                await InvalidateAsync(auth.Token);
            }
            catch (Exception ex) when (ex is not StudioException and not OperationCanceledException)
            {
                throw Translate(ex, write);
            }
        }
    }

    private async Task InvalidateAsync(string token)
    {
        await _tokenLock.WaitAsync();
        try { if (_token == token) _token = null; }
        finally { _tokenLock.Release(); }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _time.GetUtcNow() < _expires - RefreshMargin) return token;

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - RefreshMargin) return _token;

            var s = _settings.CurrentValue;
            try
            {
                var issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, NoRetry, ct);
                if (string.IsNullOrWhiteSpace(issued.AccessToken))
                    throw new StudioException(502, "studio-unavailable", "Mindbody issued no token.");
                _token = issued.AccessToken;
                _expires = issued.Expires ?? _time.GetUtcNow().AddHours(1);
                _logger.LogInformation("Mindbody staff token issued, expires {Expires:u}.", _expires);
                return _token;
            }
            catch (Exception ex) when (ex is not StudioException and not OperationCanceledException)
            {
                // our own credentials are wrong or Mindbody is down: not the caller's fault
                _logger.LogError("Mindbody token issue failed: {Type}", ex.GetType().Name);
                throw new StudioException(502, "studio-unavailable", "The studio system rejected the app's credentials or is unreachable.", ex);
            }
        }
        finally { _tokenLock.Release(); }
    }

    /// <summary>Maps an SDK failure to a caller-facing failure. 401/403/429 are ours, not the caller's.</summary>
    public Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException api when api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                _logger.LogWarning("Mindbody answered {Status} to {Method} {Uri}", (int)api.StatusCode, api.Method, api.RequestUri?.AbsolutePath);
                return new StudioException(502, "studio-unavailable", "The studio system refused the app's credentials.", ex);
            case ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300:
                // the call may have succeeded and its result cannot be read
                return write ? new UnknownOutcomeException(ex)
                             : new StudioException(502, "studio-unavailable", "The studio system answered with something unreadable.", ex);
            case ApiException api when (int)api.StatusCode == 429 || (int)api.StatusCode >= 500:
                _logger.LogWarning("Mindbody answered {Status} to {Method} {Uri}", (int)api.StatusCode, api.Method, api.RequestUri?.AbsolutePath);
                return new StudioException((int)api.StatusCode == 429 ? 503 : 502, "studio-unavailable", "The studio system is not available right now.", ex);
            case ApiException api:
                var reason = ReadReason(api);
                _logger.LogWarning("Mindbody refused {Method} {Uri}: {Status} {Reason}", api.Method, api.RequestUri?.AbsolutePath, (int)api.StatusCode, reason);
                return new StudioException(api.StatusCode == HttpStatusCode.NotFound ? 404 : 422, "studio-refused", reason, ex);
            case SdkConnectionException:    // includes SdkTimeoutException
                _logger.LogWarning("Mindbody did not answer: {Type}", ex.GetType().Name);
                return write ? new UnknownOutcomeException(ex)
                             : new StudioException(503, "studio-unavailable", "The studio system did not answer in time.", ex);
            case AuthSchemeException:
                return new StudioException(502, "studio-unavailable", "The app has no usable studio credentials.", ex);
            default:
                return ex;
        }
    }

    private static string ReadReason(ApiException api)
    {
        if (api is ApiException<RawError> raw)
        {
            try
            {
                var model = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                var msg = model?.Error?.Message;
                if (!string.IsNullOrWhiteSpace(msg)) return msg!;
            }
            catch (Exception) { /* not JSON of that shape */ }
        }
        return $"Mindbody refused the request ({(int)api.StatusCode}).";
    }
}
