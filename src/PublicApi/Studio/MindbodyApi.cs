using System;
using System.Net;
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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Mindbody refused the request (a 4xx the caller can act on). Nothing was changed at Mindbody.</summary>
public class MindbodyRefusedException : StudioException
{
    public string? Code { get; }

    public MindbodyRefusedException(string message, string? code, Exception? inner = null) : base(422, message, inner)
    {
        Code = code;
    }
}

/// <summary>A write whose outcome is unknown: Mindbody may or may not have acted. The caller must settle it.</summary>
public class MindbodyUnknownOutcomeException : Exception
{
    public MindbodyUnknownOutcomeException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// The one place the application talks to Mindbody: it owns the staff user token (a process-lifetime singleton,
/// single-flight refresh so a weeks-long run never serves a dead token) and translates every SDK failure into
/// the application's own failure types.
/// </summary>
public sealed class MindbodyApi
{
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan UnknownExpiryLifetime = TimeSpan.FromMinutes(30);

    /// <summary>Writes are sent at most once by the SDK; the application's claim and reconciliation own any retry.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyApi> _logger;
    private string? _token;
    private DateTimeOffset _tokenValidUntil;

    public MindbodyApi(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider time, ILogger<MindbodyApi> logger)
    {
        Client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId!;
    public int SiteIdNumber => _settings.SiteIdNumber;

    /// <summary>A read: failures become a 4xx/5xx <see cref="StudioException"/>.</summary>
    public async Task<T> ReadAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await WithTokenAsync(call, ct);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, ct);
        }
    }

    /// <summary>
    /// A write: Mindbody's 4xx refusals become <see cref="MindbodyRefusedException"/>; anything else that leaves
    /// the outcome unknown becomes <see cref="MindbodyUnknownOutcomeException"/>.
    /// </summary>
    public async Task<T> WriteAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await WithTokenAsync(call, ct);
        }
        catch (StudioException)
        {
            throw;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            throw Translate(ex, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A Mindbody write ended without a usable answer; the outcome is unknown.");
            throw new MindbodyUnknownOutcomeException("The outcome of the request at the studio is unknown.", ex);
        }
    }

    private async Task<T> WithTokenAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        try
        {
            return await call(token, ct);
        }
        catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // The staff token may have been revoked or expired early: drop it and try once with a fresh one.
            // A 401/403 means Mindbody did nothing, so re-sending even a write is safe.
            Invalidate(token);
            var fresh = await GetTokenAsync(ct);
            return await call(fresh, ct);
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var current = _token;
        if (current is not null && now < _tokenValidUntil)
        {
            return current;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (_token is not null && now < _tokenValidUntil)
            {
                return _token;
            }

            IssueResponse response;
            try
            {
                response = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not obtain the Mindbody staff token.");
                throw new StudioException(503, "The studio system is temporarily unavailable.", ex);
            }

            if (string.IsNullOrWhiteSpace(response.AccessToken))
            {
                throw new StudioException(503, "The studio system is temporarily unavailable.");
            }

            _token = response.AccessToken;
            var expires = response.Expires ?? now + UnknownExpiryLifetime;
            _tokenValidUntil = expires - TokenMargin;
            if (_tokenValidUntil <= now)
            {
                _tokenValidUntil = now + TimeSpan.FromMinutes(1);
            }

            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void Invalidate(string token)
    {
        if (_token == token)
        {
            _token = null;
        }
    }

    private static bool IsRefusal(Exception ex) =>
        ex is ApiException api
        && (int)api.StatusCode >= 400 && (int)api.StatusCode < 500
        && api.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);

    private StudioException Translate(Exception ex, CancellationToken ct)
    {
        switch (ex)
        {
            case OperationCanceledException:
                return new StudioException(503, ct.IsCancellationRequested
                    ? "The request was cancelled or took too long."
                    : "The studio system took too long to answer.", ex);
            case ApiException api when IsRefusal(api):
                var (message, code) = ReadMindbodyError(api);
                _logger.LogInformation("Mindbody refused a request: status {Status}, code {Code}", (int)api.StatusCode, code);
                return new MindbodyRefusedException(message, code, ex);
            case ApiException api:
                _logger.LogWarning(ex, "Mindbody answered {Status}.", (int)api.StatusCode);
                return new StudioException(502, "The studio system could not process the request.", ex);
            case SdkException:
                _logger.LogWarning(ex, "Mindbody could not be reached or answered unreadably.");
                return new StudioException(503, "The studio system is temporarily unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody.");
                return new StudioException(503, "The studio system is temporarily unavailable.", ex);
        }
    }

    /// <summary>Pulls Mindbody's own message and code out of an error body; the reason is safe to show.</summary>
    private static (string Message, string? Code) ReadMindbodyError(ApiException ex)
    {
        var fallback = $"The studio refused the request (status {(int)ex.StatusCode}).";
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    var message = error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    var code = error.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    return (string.IsNullOrWhiteSpace(message) ? fallback : $"The studio refused the request: {message}", code);
                }
            }
        }
        catch (JsonException)
        {
        }

        return (fallback, null);
    }
}
