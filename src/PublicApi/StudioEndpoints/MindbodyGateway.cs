using System;
using System.Net;
using System.Text.Json;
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
/// The one place that talks to Mindbody: holds the staff user token (issued on first use and
/// issued again before it expires, single-flight), bounds every app request with one total
/// budget, and turns every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    /// <summary>Total time one app request may spend (the mobile app retries after a while).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan RenewBeforeExpiry = TimeSpan.FromMinutes(30);
    /// <summary>Writes are never resent by the SDK; the app reconciles instead.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.CurrentValue.SiteId!;
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    /// <summary>One cancellation scope for a whole app request.</summary>
    public static CancellationTokenSource StartBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private async Task<string> GetTokenAsync(string? rejected, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            var usable = _token is not null && _token != rejected && now + RenewBeforeExpiry < _tokenExpires;
            if (usable) return _token!;

            var s = _settings.CurrentValue;
            var issued = await Client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, NoRetry, ct);
            if (string.IsNullOrEmpty(issued.AccessToken))
                throw new StudioException(424, "The studio did not issue an access token.");
            _token = issued.AccessToken;
            _tokenExpires = issued.Expires ?? now.AddHours(24);
            _logger.LogInformation("Studio staff token issued, expires {Expires}", _tokenExpires);
            return _token;
        }
        finally { _tokenLock.Release(); }
    }

    /// <summary>
    /// Runs a studio operation with the staff token. A 401/403 means the token is no longer good
    /// (expired or revoked): a fresh one is issued and the call is made once more.
    /// </summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> op, CancellationToken ct)
    {
        string? rejected = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var token = await GetTokenAsync(rejected, ct);
                try
                {
                    return await op(token, ct);
                }
                catch (ApiException ex) when (attempt == 0 && ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    rejected = token;
                    _logger.LogWarning("Studio rejected the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
                }
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, ct);
            }
        }
    }

    /// <summary>Maps any SDK failure to the app's 4xx-with-reason; connection failures stay "unknown outcome".</summary>
    public Exception Translate(Exception ex, CancellationToken ct)
    {
        switch (ex)
        {
            case StudioException se:
                return se;
            case OperationCanceledException:
                return new StudioUnknownOutcomeException("The studio did not answer in time; please try again.", ex);
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, ReasonOf(api.Error), api);
            case ApiException<IssueTokenError> api:
                _logger.LogError("Studio refused the service credentials ({Status})", (int)api.StatusCode);
                return new StudioException(424, "The studio rejected the service credentials.", ex);
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Unreadable studio response ({Status})", (int)rde.StatusCode);
                return (int)rde.StatusCode is >= 200 and < 300
                    ? new StudioUnknownOutcomeException("The studio's answer could not be read.", ex)
                    : FromStatus(rde.StatusCode, null, ex);
            case ApiException api:
                return FromStatus(api.StatusCode, null, ex);
            case SdkConnectionException:
                return new StudioUnknownOutcomeException("The studio did not answer; please try again.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are not usable");
                return new StudioException(424, "The studio credentials are not usable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling the studio");
                return new StudioException(424, "The studio request could not be completed.", ex);
        }
    }

    private StudioException FromStatus(HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Studio answered {Status}: {Reason}", code, reason);
        return code switch
        {
            400 or 404 or 409 or 422 => new StudioException(code, reason ?? "The studio refused the request.", inner),
            _ => new StudioException(424, "The studio is unavailable or refused the service request" + (reason is null ? "." : ": " + reason), inner),
        };
    }

    private static string? ReasonOf(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var msg = e.TryGetProperty("Message", out var m) ? m.GetString() : null;
                var code = e.TryGetProperty("Code", out var c) ? c.GetString() : null;
                return code is null ? msg : $"{msg} ({code})";
            }
            return text.Length > 300 ? text[..300] : text;
        }
        catch { return null; }
    }
}
