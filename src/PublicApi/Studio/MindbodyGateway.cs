using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to the Mindbody SDK: supplies the staff token, bounds each request,
/// translates every SDK failure into a <see cref="StudioException"/>, and converges writes on their key.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Overall budget for one endpoint request.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, StaffTokenProvider tokens,
        ILogger<MindbodyGateway> logger)
    {
        Client = client;
        SiteId = settings.SiteId;
        _tokens = tokens;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    /// <summary>
    /// Runs one call with the staff token. A read follows the caller (hang-up cancels it); a write passes
    /// <see cref="CancellationToken.None"/> as the abort token so only the budget bounds it.
    /// </summary>
    public async Task<T> Call<T>(Func<string, CancellationToken, Task<T>> op, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await op(token, ct);
            }
            catch (ApiException ex) when (attempt == 0 && (int)ex.StatusCode is 401 or 403)
            {
                // The staff token may have been revoked or expired early; nothing was processed. Issue a new one once.
                _logger.LogWarning("Mindbody answered {Status}; re-issuing the staff token", (int)ex.StatusCode);
                _tokens.Invalidate(token);
            }
            catch (Exception ex)
            {
                throw Translate(ex, ct);
            }
        }
    }

    /// <summary>Budget token for one request. <paramref name="abort"/> is None for writes.</summary>
    public static CancellationTokenSource NewBudget(CancellationToken abort)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(abort);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>
    /// find by key -> write -> on a refusal, transport failure or timeout find again. The provider's record
    /// is the only state kept; callers of one key in this process take turns.
    /// </summary>
    public async Task<T> Converge<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done)
            {
                _logger.LogInformation("Converge {Key}: already done", key);
                return done;
            }
            try
            {
                return await write(ct);
            }
            catch (StudioException ex)
            {
                _logger.LogWarning("Converge {Key}: write ended with {Status}; looking again", key, ex.StatusCode);
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }

    public StudioException Translate(Exception ex, CancellationToken ct)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case SdkTimeoutException:
            case OperationCanceledException:
                _logger.LogWarning(ex, "Mindbody did not answer in time");
                return new StudioException(504, "The studio system did not answer in time. Please try again.");
            case SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody unreachable");
                return new StudioException(503, "The studio system is unreachable. Please try again.");
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials rejected or missing");
                return new StudioException(503, "The studio system is unavailable.");
            case ApiException<RawError> raw:
            {
                var (code, reason, message) = ReadBody(raw.Error);
                return FromStatus((int)raw.StatusCode, code, reason, message, ex);
            }
            case ApiException api:
                // includes ResponseDeserializationException: the server answered but the body is unreadable
                return FromStatus((int)api.StatusCode, null, null, null, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(502, "The studio system failed to process the request.");
        }
    }

    private static (string? Code, string? Reason, string? Message) ReadBody(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                string? S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                return (S("Code"), S("ReasonCode"), S("Message"));
            }
        }
        catch
        {
            // not JSON (a gateway page): no detail
        }
        return (null, null, null);
    }

    private StudioException FromStatus(int status, string? code, string? reason, string? message, Exception ex)
    {
        _logger.LogWarning("Mindbody refused with {Status} code={Code} reason={Reason}", status, code, reason);
        var detail = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        switch (status)
        {
            case < 300:
                // a 2xx whose body could not be read: the outcome is unknown, the caller's write path looks again
                return new StudioException(502, "The studio system's answer could not be read.", ex);
            case 401:
            case 403:
                // OUR credentials/permissions: the shopper did nothing wrong.
                return new StudioException(502, "The studio system is unavailable.", ex);
            case 429:
                return new StudioException(503, "The studio system is busy. Please try again.", ex);
            case >= 500:
                return new StudioException(502, "The studio system failed to process the request.", ex);
            case 404:
                return new StudioException(404, detail ?? "Not found.", ex);
            case 409:
            case 422:
                return new StudioException(status, detail ?? "The request conflicts with the studio's records.", ex);
            default:
                if (detail == null)
                    return new StudioException(400, "The studio system refused the request.", ex);
                var lower = detail.ToLowerInvariant();
                var conflict = lower.Contains("already") || lower.Contains("full") || lower.Contains("no spots") ||
                               lower.Contains("capacity") || lower.Contains("not available") ||
                               lower.Contains("double");
                return new StudioException(conflict ? 409 : 400, detail, ex);
        }
    }
}

/// <summary>Issues, caches and re-issues the single studio staff token; one refresh at a time.</summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider clock,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        if (Current() is { } t) return t;
        await _gate.WaitAsync(ct);
        try
        {
            if (Current() is { } again) return again;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(503, "The studio system is unavailable.");
                lock (_lock)
                {
                    _token = response.AccessToken;
                    // Expires is UTC; when missing assume the documented 24 h.
                    _expires = response.Expires ?? _clock.GetUtcNow().AddHours(24);
                }
                _logger.LogInformation("Issued a studio staff token valid until {Expires:u}", _expires);
                return response.AccessToken;
            }
            catch (StudioException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (ApiException<IssueTokenError> ex)
            {
                _logger.LogError("Staff token refused with {Status}", (int)ex.StatusCode);
                throw new StudioException(503, "The studio system is unavailable.", ex);
            }
            catch (SdkTimeoutException ex)
            {
                throw new StudioException(504, "The studio system did not answer in time.", ex);
            }
            catch (SdkException ex)
            {
                _logger.LogError(ex, "Staff token could not be issued");
                throw new StudioException(503, "The studio system is unavailable.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate(string token)
    {
        lock (_lock)
        {
            if (_token == token) _token = null;
        }
    }

    private string? Current()
    {
        lock (_lock)
        {
            return _token != null && _clock.GetUtcNow() < _expires - Margin ? _token : null;
        }
    }
}
