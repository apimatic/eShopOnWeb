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
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to Mindbody: owns the staff user token (re-issued before it expires, so a process that runs for
/// weeks never holds a stale one), the per-request time budget, and the translation of SDK failures into <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Whole-request budget seen by the mobile app.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    /// <summary>Budget for the re-read that settles a write whose answer was lost.</summary>
    public static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TokenFallbackLifetime = TimeSpan.FromMinutes(30);

    /// <summary>For writes: the SDK must not resend them; the app owns retries through its claims.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpiresUtc;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
        _time = TimeProvider.System;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId!;
    public int SiteIdNumber => int.Parse(_settings.SiteId!);

    /// <summary>A linked token that ends the request after <see cref="Budget"/>. Writes are not tied to the caller's connection.</summary>
    public CancellationTokenSource NewBudget(CancellationToken requestAborted, bool write)
    {
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>Runs one SDK call with the staff token; reissues the token once on a 401.</summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var token = await GetTokenAsync(ct);
                try
                {
                    return await call(token, ct);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    // The user token may have been revoked or expired early: drop it and ask again, once.
                    _logger.LogWarning("Mindbody answered 401 for {Method}; reissuing the staff token", ex.Method);
                    await InvalidateTokenAsync(token);
                }
            }
        }
        catch (StudioException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogError("The Mindbody call exceeded its time budget");
            throw write
                ? new StudioOutcomeUnknownException(new TimeoutException("The studio call exceeded its time budget."))
                : new StudioException(504, "The studio service did not answer in time.", "StudioUnavailable");
        }
        catch (Exception ex) when (ex is SdkException or JsonException or FormatException)
        {
            throw Translate(ex, write);
        }
    }

    private async Task InvalidateTokenAsync(string staleToken)
    {
        await _tokenLock.WaitAsync();
        try
        {
            if (_token == staleToken) _token = null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_token is { } cached && now < _tokenExpiresUtc - TokenRefreshMargin) return cached;

        await _tokenLock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (_token is { } again && now < _tokenExpiresUtc - TokenRefreshMargin) return again;

            IssueResponse issued;
            try
            {
                issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);
            }
            catch (ApiException ex)
            {
                _logger.LogError("Mindbody refused to issue a staff token ({Status}); check the Mindbody credentials", (int)ex.StatusCode);
                throw new StudioException(503, "The studio service is not available right now.", "StudioAuthFailed", ex);
            }

            if (string.IsNullOrWhiteSpace(issued.AccessToken))
                throw new StudioException(503, "The studio service is not available right now.", "StudioAuthFailed");

            _token = issued.AccessToken;
            _tokenExpiresUtc = issued.Expires ?? now + TokenFallbackLifetime;
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>Maps an SDK failure to a studio failure. For a write, an unanswered attempt is an unknown outcome.</summary>
    public StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case SdkTimeoutException or SdkConnectionException:
                _logger.LogError(ex, "Mindbody did not answer");
                return write
                    ? new StudioOutcomeUnknownException(ex)
                    : new StudioException(ex is SdkTimeoutException ? 504 : 503, "The studio service did not answer in time.", "StudioUnavailable", ex);
            case ResponseDeserializationException rd:
                _logger.LogError(rd, "Mindbody sent a response that could not be read (HTTP {Status})", (int)rd.StatusCode);
                if ((int)rd.StatusCode is >= 200 and < 300)
                    return write ? new StudioOutcomeUnknownException(rd) : new StudioException(502, "The studio service sent an unreadable answer.", "StudioBadResponse", rd);
                return MapStatus(rd.StatusCode, null, null, rd);
            case ApiException<RawError> api:
            {
                var (message, code) = ReadError(api.Error);
                _logger.LogWarning("Mindbody refused {Method} with {Status} {Code}: {Message}", api.Method, (int)api.StatusCode, code, message);
                return MapStatus(api.StatusCode, message, code, api);
            }
            case ApiException api:
                _logger.LogWarning("Mindbody refused {Method} with {Status}", api.Method, (int)api.StatusCode);
                return MapStatus(api.StatusCode, null, null, api);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody API credentials are missing or unusable");
                return new StudioException(503, "The studio service is not available right now.", "StudioAuthFailed", ex);
            default:
                _logger.LogError(ex, "Unexpected Mindbody SDK failure");
                return new StudioException(502, "The studio service failed.", "StudioError", ex);
        }
    }

    private static StudioException MapStatus(HttpStatusCode status, string? message, string? code, Exception inner)
    {
        var s = (int)status;
        return s switch
        {
            404 => new StudioException(404, message ?? "Not found.", code, inner),
            409 => new StudioException(409, message ?? "Conflict.", code, inner),
            401 or 403 => new StudioException(502, "The studio service refused the request.", "StudioAuthFailed", inner),
            429 => new StudioException(503, "The studio service is busy; try again shortly.", "StudioBusy", inner),
            >= 400 and < 500 => new StudioException(422, message ?? "The studio rejected the request.", code, inner),
            _ => new StudioException(502, "The studio service failed.", "StudioError", inner),
        };
    }

    private static (string? Message, string? Code) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var m = e.TryGetProperty("Message", out var mv) && mv.ValueKind == JsonValueKind.String ? mv.GetString() : null;
                var c = e.TryGetProperty("Code", out var cv) ? cv.ToString() : null;
                return (m, c);
            }
        }
        catch (JsonException)
        {
        }

        return (null, null);
    }

    /// <summary>The SiteId header for operations whose request record has no SiteId member (GetSites).</summary>
    public RequestOptions SiteHeader() => new() { Headers = [new HeaderParam("SiteId", SiteId)] };
}
