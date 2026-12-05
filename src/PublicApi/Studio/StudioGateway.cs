using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that calls the Mindbody SDK: supplies the staff token, re-sends once after a refused token and
/// converts every SDK failure into a <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public class StudioGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<StudioGateway> _logger;

    public StudioGateway(MindbodyPublicApiClient client, StudioOptions options, StaffTokenProvider tokens, ILogger<StudioGateway> logger)
    {
        Client = client;
        SiteId = options.SiteId;
        _tokens = tokens;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }
    public int SiteIdNumber => int.TryParse(SiteId, out var id) ? id : 0;

    /// <summary>Call that needs no staff token.</summary>
    public Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
        => Guard(() => call(ct));

    /// <summary>Call that carries the staff token.</summary>
    public async Task<T> Staff<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await Guard(() => _tokens.GetAsync(ct));
        try
        {
            return await Guard(() => call(token, ct));
        }
        catch (StudioException ex) when (ex.Code == "provider_auth" && !ex.OutcomeUnknown)
        {
            // The provider refused our token before acting on the call: issue a new one and send once more.
            _tokens.Invalidate(token);
            var fresh = await Guard(() => _tokens.GetAsync(ct));
            return await Guard(() => call(fresh, ct));
        }
    }

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ApiException<RawError> ex)
        {
            throw Map((int)ex.StatusCode, ex.Error.ReadAsString(), ex);
        }
        catch (ApiException<IssueTokenError> ex)
        {
            _logger.LogError("Mindbody token request refused: HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "provider_auth", "The studio system refused the app's credentials.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError("Mindbody answer could not be read: HTTP {Status} {Target}", status, ex.TargetType.Name);
            if (status is >= 200 and < 300)
                throw new StudioException(502, "provider_unreadable", "The studio system answered with something unreadable.", ex) { OutcomeUnknown = true };
            throw Map(status, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Mindbody did not answer within {Timeout}", ex.Timeout);
            throw new StudioException(503, "provider_timeout", "The studio system did not answer in time.", ex) { OutcomeUnknown = true };
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Mindbody unreachable");
            throw new StudioException(503, "provider_unreachable", "The studio system could not be reached.", ex) { OutcomeUnknown = true };
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody credentials missing");
            throw new StudioException(502, "provider_auth", "The studio system credentials are not configured.", ex);
        }
    }

    private StudioException Map(int status, string? body, Exception inner)
    {
        var (code, message) = ReadError(body);
        _logger.LogWarning("Mindbody refused a call: HTTP {Status} code {Code}", status, code);
        return status switch
        {
            401 or 403 => new StudioException(502, "provider_auth", "The studio system refused the app's credentials.", inner),
            404 => new StudioException(404, "not_found", message ?? "The studio system does not know that.", inner),
            408 or 425 or 429 => new StudioException(503, "provider_busy", "The studio system is busy, try again shortly.", inner),
            >= 400 and < 500 => new StudioException(409, "provider_refused", message ?? "The studio system refused the request.", inner),
            _ => new StudioException(502, "provider_error", "The studio system failed to process the request.", inner),
        };
    }

    private static (string? Code, string? Message) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);
            var node = root.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object ? e : root;
            string? Str(string n) => node.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return (Str("Code"), Str("Message"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
