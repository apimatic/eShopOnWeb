using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.ErrorResponse;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place where Mindbody calls are bounded and where SDK failures become <see cref="StudioException"/>s.
/// Every failure kind is mapped the same way for every call site.
/// </summary>
public class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeSpan _budget;

    public MindbodyGateway(StaffTokenProvider tokens, IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _tokens = tokens;
        _logger = logger;
        _budget = TimeSpan.FromSeconds(settings.Value.RequestBudgetSeconds);
    }

    /// <summary>Deadline for everything one HTTP request does against Mindbody.</summary>
    public CancellationTokenSource StartBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(_budget);
        return cts;
    }

    /// <summary>A call that needs no staff token.</summary>
    public async Task<T> PublicAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await RunAsync(operation, async () => await call(ct), ct, token: null);
        }
        catch (StudioException ex) when (ex.StatusCode == 401)
        {
            throw UpstreamAuth(ex);
        }
    }

    // Our own credentials were refused: the shopper did nothing wrong and cannot fix it.
    private static StudioException UpstreamAuth(StudioException ex) =>
        new(502, "The studio system is unavailable right now.", false, ex);

    /// <summary>A call made with the staff token; a rejected token is replaced once.</summary>
    public async Task<T> StaffAsync<T>(string operation, Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await RunAsync(operation, async () => await call(token, ct), ct, token);
            }
            catch (StudioException ex) when (ex.StatusCode == 401 && attempt > 0)
            {
                throw UpstreamAuth(ex);
            }
            catch (StudioException ex) when (ex.StatusCode == 401)
            {
                // The provider says our token is not valid (expired, revoked): get a new one and replay once.
                _logger.LogWarning("Mindbody rejected the staff token during {Operation}; re-issuing", operation);
                await _tokens.InvalidateAsync(token, ct);
            }
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        try
        {
            return await _tokens.GetAsync(ct);
        }
        catch (Exception ex) when (ex is ApiException or SdkException or InvalidOperationException)
        {
            _logger.LogError(ex, "Could not issue a Mindbody staff token");
            throw new StudioException(502, "The studio system is unavailable right now.", false, ex);
        }
    }

    private async Task<T> RunAsync<T>(string operation, Func<Task<T>> call, CancellationToken ct, string? token)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Map(operation, ex.StatusCode, ex.Error.ReadAsString(), ex, token);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Mindbody {Operation} returned an unreadable body ({Status})", operation, (int)ex.StatusCode);
            var success = (int)ex.StatusCode is >= 200 and < 300;
            throw success
                ? new StudioException(502, "The studio system gave an answer we could not read.", true, ex)
                : Map(operation, ex.StatusCode, null, ex, token);
        }
        catch (ApiException ex)
        {
            // A typed error body (the token calls) or any other answer.
            throw Map(operation, ex.StatusCode, null, ex, token);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Mindbody {Operation} timed out", operation);
            throw new StudioException(504, "The studio system did not answer in time.", true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Mindbody {Operation} connection failed", operation);
            throw new StudioException(502, "The studio system could not be reached.", true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody {Operation}: API credentials missing or unusable", operation);
            throw new StudioException(502, "The studio system is unavailable right now.", false, ex);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogError("Mindbody {Operation} exceeded the request budget", operation);
            throw new StudioException(504, "The studio system did not answer in time.", true, ex);
        }
    }

    private StudioException Map(string operation, HttpStatusCode status, string? body, Exception ex, string? token)
    {
        var code = (int)status;
        var reason = ReadReason(body);
        _logger.LogWarning("Mindbody {Operation} answered {Status}: {Reason}", operation, code, Cap(reason));

        if (code == 401) return new StudioException(401, "Mindbody rejected the staff token.", false, ex);
        if (code == 403 || code == 429)
            return new StudioException(502, "The studio system is unavailable right now.", false, ex);
        if (code == 404) return new StudioException(404, reason ?? "Not found.", false, ex);
        if (code == 409) return new StudioException(409, reason ?? "Conflict.", false, ex);
        if (code is >= 400 and < 500)
            return new StudioException(code == 422 ? 422 : 400, reason ?? "The studio rejected the request.", false, ex);
        return new StudioException(502, "The studio system had a problem.", true, ex);
    }

    private static string? Cap(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private static string? ReadReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) &&
                err.ValueKind == JsonValueKind.Object &&
                err.TryGetProperty("Message", out var msg) && msg.ValueKind == JsonValueKind.String)
                return Cap(msg.GetString());
        }
        catch (JsonException)
        {
        }
        return null;
    }
}
