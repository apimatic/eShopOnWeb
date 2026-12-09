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
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to Mindbody: holds the staff token (issued on demand and refreshed before it
/// expires, so a process that runs for weeks keeps working), supplies SiteId/Authorization, and turns SDK
/// failures into <see cref="StudioException"/>s.
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(10);

    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly TimeProvider _time;
    private string? _token;
    private DateTimeOffset _tokenExpires;

    /// <summary>Writes are never resent by the SDK: our own code owns re-sending via reconciliation.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<MindbodyGateway> logger, TimeProvider? time = null)
    {
        Client = client;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>
    /// Runs one Mindbody call with the current staff token. A 401/403 (token revoked or rejected) reissues
    /// the token and repeats the call once - a rejected call performed nothing.
    /// </summary>
    public async Task<T> CallAsync<T>(Func<string, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException<RawError> ex) when (attempt == 0
                && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden))
            {
                _logger.LogWarning("Mindbody rejected the staff token ({Status}); reissuing it once", (int)ex.StatusCode);
                if (_token == token) _token = null;
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
            {
                throw Translate(ex, write);
            }
        }
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (TokenValid()) return _token!;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (TokenValid()) return _token!;
            var s = _settings.CurrentValue;
            try
            {
                var response = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(503, "The studio's staff sign-in returned no token.");
                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? _time.GetUtcNow().AddHours(1);
                _logger.LogInformation("Issued a Mindbody staff token expiring {Expires:o}", _tokenExpires);
                return _token;
            }
            catch (StudioException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (ApiException<IssueTokenError> ex)
            {
                // Our credentials or site mapping are wrong: the caller did nothing wrong and cannot fix it.
                _logger.LogError("Mindbody refused the staff credentials (HTTP {Status})", (int)ex.StatusCode);
                throw new StudioException(503, "The studio's staff credentials were rejected.", "StaffCredentials", ex);
            }
            catch (Exception ex)
            {
                throw Translate(ex, write: false);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private bool TokenValid() => _token != null && _time.GetUtcNow() < _tokenExpires - TokenMargin;

    /// <summary>Maps SDK failures to our boundary: a 4xx the caller can act on stays a 4xx, our own fault or an unknown is 5xx.</summary>
    public StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
            {
                var (code, message) = ReadError(api.Error);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody answered HTTP {Status} code {Code}", status, code);
                message = string.IsNullOrWhiteSpace(message) ? $"The studio system answered HTTP {status}." : message;
                if (status == 404) return new StudioException(404, message, code, ex);
                if (status == 401 || status == 403) return new StudioException(503, "The studio system refused the request.", code, ex);
                if (status == 429) return new StudioException(503, "The studio system is busy; try again shortly.", code, ex);
                if (status >= 500)
                    return write
                        ? new StudioUnknownOutcomeException("The studio system failed while handling the request.", ex)
                        : new StudioException(503, "The studio system is unavailable.", code, ex);
                if (status == 409) return new StudioException(409, message, code, ex);
                return new StudioException(400, message, code, ex);
            }
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Mindbody answered with a body that could not be read");
                return write && (int)rde.StatusCode is >= 200 and < 300
                    ? new StudioUnknownOutcomeException("The studio system's answer could not be read.", ex)
                    : new StudioException(503, "The studio system's answer could not be processed.", null, ex);
            case SdkConnectionException conn:
                _logger.LogWarning(conn, "Mindbody could not be reached or did not answer");
                return write
                    ? new StudioUnknownOutcomeException("The studio system did not confirm the request.", ex)
                    : new StudioException(503, "The studio system could not be reached.", null, ex);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Mindbody credentials are missing or unusable");
                return new StudioException(503, "The studio system is not configured correctly.", null, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(503, "The studio system call failed.", null, ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var model = raw.ReadAsJson<ApiErrorResponseModel>();
            if (model?.Error is { } e) return (e.Code, e.Message);
        }
        catch (Exception) { /* not JSON: fall through */ }
        try
        {
            var text = raw.ReadAsString();
            if (!string.IsNullOrWhiteSpace(text)) return (null, text.Length > 300 ? text[..300] : text);
        }
        catch (Exception) { /* nothing readable */ }
        return (null, null);
    }
}
