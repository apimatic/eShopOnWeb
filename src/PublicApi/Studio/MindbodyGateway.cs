using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What every Mindbody call needs: the site and the staff user token.</summary>
public readonly record struct MindbodyCall(string SiteId, string Token);

/// <summary>
/// The one place that talks to the Mindbody SDK client. It holds the staff user token (issued on first
/// use, re-issued before it expires, dropped and re-issued when Mindbody rejects it), and it turns every
/// SDK failure into either a <see cref="StudioException"/> (a 4xx or 503 with a reason) or, for a write
/// whose connection failed, an <see cref="UnknownOutcomeException"/> that the caller settles with a re-read.
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan TokenSafetyMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;

    public string SiteId => _options.CurrentValue.SiteId!.Trim();

    public Task<T> ReadAsync<T>(Func<MindbodyCall, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, write: false, ct);

    /// <summary>A write: a connection failure surfaces as <see cref="UnknownOutcomeException"/>.</summary>
    public Task<T> WriteAsync<T>(Func<MindbodyCall, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, write: true, ct);

    private async Task<T> ExecuteAsync<T>(Func<MindbodyCall, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(attempt > 0, ct);
            try
            {
                return await call(new MindbodyCall(SiteId, token), ct);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && IsRejectedToken(ex))
            {
                // Nothing was done with a rejected token: drop it and send the call once more with a new one.
                _logger.LogWarning("Mindbody rejected the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
                Invalidate(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(ex, write);
            }
        }
    }

    private static bool IsRejectedToken(ApiException<RawError> ex)
    {
        if ((int)ex.StatusCode == 401) return true;
        var (code, _) = ReadError(ex.Error);
        return code is not null && code.Contains("token", StringComparison.OrdinalIgnoreCase);
    }

    private void Invalidate(string token)
    {
        if (_token == token) _token = null;
    }

    private async Task<string> GetTokenAsync(bool forceNew, CancellationToken ct)
    {
        if (!forceNew && _token is not null && DateTimeOffset.UtcNow < _tokenExpires - TokenSafetyMargin)
            return _token;

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!forceNew && _token is not null && DateTimeOffset.UtcNow < _tokenExpires - TokenSafetyMargin)
                return _token;
            var opts = _options.CurrentValue;
            try
            {
                var issued = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = opts.SiteId!.Trim(),
                    Body = new IssueRequest { Username = opts.Username, Password = opts.Password },
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(issued.AccessToken))
                    throw StudioException.Unavailable("The studio did not issue an access token.");
                _token = issued.AccessToken;
                _tokenExpires = issued.Expires ?? DateTimeOffset.UtcNow.AddHours(24);
                return _token;
            }
            catch (StudioException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ApiException<IssueTokenError> ex)
            {
                _logger.LogError("Mindbody refused to issue a staff token: HTTP {Status}", (int)ex.StatusCode);
                throw StudioException.Unavailable("The studio integration is not available right now.", ex);
            }
            catch (SdkException ex)
            {
                _logger.LogError("Issuing the Mindbody staff token failed: {Type}", ex.GetType().Name);
                throw StudioException.Unavailable("The studio integration is not available right now.", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<TimeZoneInfo> GetSiteTimeZoneAsync(CancellationToken ct)
    {
        var site = int.Parse(SiteId);
        var response = await ReadAsync((c, t) => _client.SiteApi.GetSites(
            new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
            {
                RequestSiteIds = [site],
                Authorization = c.Token,
            },
            // The sites operation has no SiteId member on its request, but the API still needs the header.
            new MindbodyPublicApi.Core.RequestOptions
            {
                Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", c.SiteId)],
            }, cancellationToken: t), ct);
        var id = response.Sites?.FirstOrDefault(s => s.Id == site)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw StudioException.Unavailable("The studio did not report its time zone.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windowsId))
                return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var ianaId))
                return TimeZoneInfo.FindSystemTimeZoneById(ianaId);
            _logger.LogError("Unknown studio time zone {Zone}", id);
            throw StudioException.Unavailable("The studio's time zone is not recognised.", ex);
        }
    }

    /// <summary>Turns an SDK failure into the app's own failure types. Carries only caller-safe text.</summary>
    private Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                var (code, message) = ReadError(api.Error);
                _logger.LogWarning("Mindbody refused a call: HTTP {Status}, code {Code}", (int)api.StatusCode, code);
                return FromStatus((int)api.StatusCode, message, api);

            case ResponseDeserializationException bad:
                _logger.LogError("Mindbody answered with a body that could not be read: HTTP {Status}, {Target}", (int)bad.StatusCode, bad.TargetType.Name);
                if ((int)bad.StatusCode is >= 200 and < 300)
                    return write ? new UnknownOutcomeException(bad) : StudioException.Unavailable("The studio's answer could not be read.", bad);
                return FromStatus((int)bad.StatusCode, null, bad);

            case ApiException other:
                _logger.LogWarning("Mindbody answered HTTP {Status}", (int)other.StatusCode);
                return FromStatus((int)other.StatusCode, null, other);

            case SdkConnectionException conn:   // includes SdkTimeoutException
                _logger.LogError("Mindbody did not answer: {Type}", conn.GetType().Name);
                return write ? new UnknownOutcomeException(conn) : StudioException.Unavailable("The studio did not answer in time.", conn);

            case AuthSchemeException auth:
                _logger.LogError("The Mindbody credentials are not usable");
                return StudioException.Unavailable("The studio integration is not available right now.", auth);

            case SdkException sdk:
                _logger.LogError("Mindbody call failed: {Type}", sdk.GetType().Name);
                return StudioException.Unavailable("The studio integration is not available right now.", sdk);

            default:
                return ex;
        }
    }

    private static StudioException FromStatus(int status, string? message, Exception inner)
    {
        var reason = string.IsNullOrWhiteSpace(message) ? null : message;
        return status switch
        {
            401 or 403 => StudioException.Unavailable("The studio integration is not available right now.", inner),
            404 => new StudioException(404, reason ?? "The studio could not find it.", inner),
            409 => new StudioException(409, reason ?? "The studio reports a conflict.", inner),
            408 or 429 or >= 500 => StudioException.Unavailable("The studio is not available right now.", inner),
            >= 400 => new StudioException(400, reason ?? "The studio refused the request.", inner),
            _ => StudioException.Unavailable("The studio gave an unexpected answer.", inner),
        };
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var model = raw.ReadAsJson<ApiErrorResponseModel>();
            return (model?.Error?.Code, model?.Error?.Message);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return (null, null);
        }
    }
}
