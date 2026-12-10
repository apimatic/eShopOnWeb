using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: owns the SDK client (long-lived), the staff user token (issued, cached and
/// renewed before it expires) and the translation of every SDK failure into <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    // The staff token lives 24 hours; renew well before it ends so a long-running process never presents a dead token.
    private static readonly TimeSpan RenewMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenValidUntil;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<MindbodyGateway> logger, TimeProvider time)
    {
        Client = client;
        SiteId = settings.SiteId!;
        _settings = settings;
        _logger = logger;
        _time = time;
    }

    /// <summary>Runs a read. Retries once with a fresh token when the staff token was rejected.</summary>
    public Task<T> ReadAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
        => RunAsync(call, write: false, ct);

    /// <summary>Runs a write: the SDK never resends it, and a connection failure surfaces as an unknown outcome.</summary>
    public Task<T> WriteAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
        => RunAsync(call, write: true, ct);

    private async Task<T> RunAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        var options = new RequestOptions { MaxRetries = write ? 0 : 2 };
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(token, options, ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // The token was refused, so nothing was done: renew it and send once more.
                _logger.LogWarning("Mindbody rejected the staff token; issuing a new one.");
                await InvalidateAsync(token);
            }
            catch (Exception ex) when (ex is not StudioException and not OperationCanceledException)
            {
                throw Translate(ex, write);
            }
        }
    }

    private async Task InvalidateAsync(string rejected)
    {
        await _tokenLock.WaitAsync();
        try
        {
            if (_token == rejected) _token = null;
        }
        finally { _tokenLock.Release(); }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (TokenUsable()) return _token!;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (TokenUsable()) return _token!;
            IssueResponse issued;
            try
            {
                issued = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, new RequestOptions { MaxRetries = 1 }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("Could not issue the Mindbody staff token: {Type}", ex.GetType().Name);
                throw Translate(ex, write: false);
            }

            if (string.IsNullOrWhiteSpace(issued.AccessToken))
                throw new StudioException(503, "The studio is temporarily unavailable.");
            _token = issued.AccessToken;
            var now = _time.GetUtcNow();
            _tokenValidUntil = issued.Expires is { } e && e > now ? e : now + FallbackLifetime;
            return _token;
        }
        finally { _tokenLock.Release(); }
    }

    private bool TokenUsable() => _token is not null && _time.GetUtcNow() < _tokenValidUntil - RenewMargin;

    private Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, api.Error, write, api);
            case ApiException<MindbodyPublicApi.Errors.IssueTokenError> issue:
                _logger.LogError("Mindbody refused the staff login ({Status}); check the Mindbody credentials.", (int)issue.StatusCode);
                return new StudioException(503, "The studio is temporarily unavailable.", ex);
            case ResponseDeserializationException de:
                // 2xx: the call may have succeeded but cannot be read; otherwise the provider rejected it.
                if ((int)de.StatusCode is >= 200 and < 300 && write)
                    return new StudioUnknownOutcomeException("The studio did not confirm the request.", ex);
                return new StudioException(503, "The studio returned an answer that could not be processed.", ex);
            case SdkConnectionException when write: // includes SdkTimeoutException
                return new StudioUnknownOutcomeException("The studio did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio did not answer in time.", ex);
            case AuthSchemeException:
                _logger.LogError("Mindbody credentials are missing or were refused.");
                return new StudioException(503, "The studio is temporarily unavailable.", ex);
            case HttpRequestException:
                return write
                    ? new StudioUnknownOutcomeException("The studio did not answer.", ex)
                    : new StudioException(503, "The studio did not answer.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(503, "The studio is temporarily unavailable.", ex);
        }
    }

    private StudioException FromStatus(HttpStatusCode status, RawError raw, bool write, Exception inner)
    {
        var (code, message) = ReadError(raw);
        _logger.LogWarning("Mindbody answered {Status} {Code}", (int)status, code);
        var s = (int)status;
        if (s is 401 or 403 or 408 or 429 || (s >= 500 && !write))
            return new StudioException(503, "The studio is temporarily unavailable.", inner);
        if (s >= 500)
            return new StudioUnknownOutcomeException("The studio did not confirm the request.", inner);
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!;
        if (s == 404) return new StudioException(404, reason, inner) { ProviderCode = code };
        if (s == 409) return new StudioException(409, reason, inner) { ProviderCode = code };
        var c = code ?? "";
        var conflict = c.Contains("Full", StringComparison.OrdinalIgnoreCase) || c.Contains("Already", StringComparison.OrdinalIgnoreCase)
            || c.Contains("Capacity", StringComparison.OrdinalIgnoreCase) || c.Contains("Payment", StringComparison.OrdinalIgnoreCase)
            || c.Contains("Unpaid", StringComparison.OrdinalIgnoreCase) || c.Contains("Double", StringComparison.OrdinalIgnoreCase);
        return new StudioException(conflict ? 409 : 400, reason, inner) { ProviderCode = code };
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsBytes());
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                return (e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
                        e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }
}
