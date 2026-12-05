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

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: it holds the staff token (re-issued before it expires, and once more when
/// Mindbody refuses it) and turns every failure of the SDK into a <see cref="MindbodyException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Writes are never resent by the SDK; the application owns their retries.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly StudioOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        IOptions<StudioOptions> options, TimeProvider time, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public StudioOptions Options => _options;
    public TimeProvider Time => _time;

    /// <summary>The site id sent on every request, read live so a rotated value needs no restart.</summary>
    public string SiteId => _settings.CurrentValue.SiteId ?? string.Empty;

    /// <summary>A token that lives at least the configured margin longer.</summary>
    private async Task<string> GetTokenAsync(bool forceNew, string? rejected, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var margin = TimeSpan.FromMinutes(_options.TokenMarginMinutes);
            var stale = _token is null || _tokenExpires - _time.GetUtcNow() <= margin;
            // A forced re-issue only happens when the rejected token is still the cached one
            // (another request may already have replaced it).
            var rejectedIsCurrent = rejected is not null && rejected == _token;
            if (!stale && !(forceNew && rejectedIsCurrent))
                return _token!;

            var s = _settings.CurrentValue;
            IssueResponse issued;
            try
            {
                issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Translate(ex);
            }

            if (string.IsNullOrEmpty(issued.AccessToken))
                throw new MindbodyException("Mindbody issued no token.", null, null, null, false, null);

            _token = issued.AccessToken;
            // No declared expiry: assume the documented 24 hours so it is still re-issued.
            _tokenExpires = issued.Expires ?? _time.GetUtcNow().AddHours(24);
            _logger.LogInformation("Mindbody staff token issued; it expires at {Expires:o}", _tokenExpires);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>
    /// Runs one Mindbody call with the staff token. When Mindbody refuses the token, a fresh one is issued and the same
    /// call is sent once more (a refused call did nothing).
    /// </summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(false, null, ct);
        try
        {
            return await call(token, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var translated = ex as MindbodyException ?? Translate(ex);
            if (!translated.IsAuthRefusal)
                throw translated;

            _logger.LogWarning("Mindbody refused the staff token ({Status} {Code}); issuing a new one", (int?)translated.Status, translated.Code);
            token = await GetTokenAsync(true, token, ct);
            try
            {
                return await call(token, ct);
            }
            catch (Exception ex2) when (ex2 is not OperationCanceledException)
            {
                throw ex2 as MindbodyException ?? Translate(ex2);
            }
        }
    }

    /// <summary>Every failure of the SDK in one place.</summary>
    public MindbodyException Translate(Exception ex)
    {
        switch (ex)
        {
            case MindbodyException m:
                return m;
            case ApiException<IssueTokenError> api:
                {
                    string? code = null, message = null, reason = null;
                    if (api.Error.TryGetApiErrorResponseModel(out var model))
                    {
                        code = model.Error?.Code;
                        message = model.Error?.Message;
                        reason = model.Error?.ReasonCode;
                    }
                    return Log(new MindbodyException(message ?? $"Mindbody answered {(int)api.StatusCode}.", api.StatusCode, code, reason, false, ex));
                }
            case ApiException<RawError> api:
                {
                    string? code = null, message = null, reason = null;
                    try
                    {
                        var model = api.Error.ReadAsJson<ApiErrorResponseModel>();
                        code = model?.Error?.Code;
                        message = model?.Error?.Message;
                        reason = model?.Error?.ReasonCode;
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        // the body is not the documented error shape; the status alone is kept
                    }
                    return Log(new MindbodyException(message ?? $"Mindbody answered {(int)api.StatusCode}.", api.StatusCode, code, reason, false, ex));
                }
            case ApiException api: // ResponseDeserializationException and any other server answer
                return Log(new MindbodyException($"Mindbody answered {(int)api.StatusCode} with a body that could not be read.", api.StatusCode, null, null, false, ex));
            case SdkConnectionException: // includes SdkTimeoutException
                return Log(new MindbodyException("Mindbody did not answer.", null, null, null, true, ex));
            case AuthSchemeException:
                return Log(new MindbodyException("The Mindbody credentials are missing or could not be applied.", HttpStatusCode.Unauthorized, null, null, false, ex));
            default:
                return Log(new MindbodyException("Unexpected failure calling Mindbody.", null, null, null, false, ex));
        }
    }

    private MindbodyException Log(MindbodyException m)
    {
        _logger.LogWarning("Mindbody call failed: status {Status}, code {Code}, reason {Reason}, noResponse {NoResponse}",
            (int?)m.Status, m.Code, m.ReasonCode, m.NoResponse);
        return m;
    }
}
