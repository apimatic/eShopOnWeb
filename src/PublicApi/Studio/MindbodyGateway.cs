using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What one Mindbody call needs: the client, the site, the staff token and the call's token.</summary>
public sealed record MindbodyCall(MindbodyPublicApiClient Client, string SiteId, string Authorization, RequestOptions? Options, CancellationToken Ct);

/// <summary>
/// The one place that fronts the SDK: holds the staff token, bounds every endpoint call with one total budget,
/// never lets the SDK resend a write, and turns every SDK failure into a <see cref="StudioException"/>
/// (a status and a reason the caller can act on) or, for a write that may have landed, an <see cref="UnknownOutcomeException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Total time one endpoint call may take, so the first call does not outlive the mobile app's patience.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>A token source that ends after the total budget or when the caller goes away.</summary>
    public static CancellationTokenSource CreateBudget(CancellationToken requestAborted, TimeSpan? budget = null)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(budget ?? Budget);
        return cts;
    }

    public Task<T> Read<T>(Func<MindbodyCall, Task<T>> call, CancellationToken ct) => Run(call, write: false, what: null, ct);

    /// <summary>A write: the SDK never resends it; a failure after the studio may have acted is an <see cref="UnknownOutcomeException"/>.</summary>
    public Task<T> Write<T>(string what, Func<MindbodyCall, Task<T>> call, CancellationToken ct) => Run(call, write: true, what, ct);

    private async Task<T> Run<T>(Func<MindbodyCall, Task<T>> call, bool write, string? what, CancellationToken ct)
    {
        string? rejected = null;
        for (var attempt = 0; ; attempt++)
        {
            var auth = await _tokens.GetAsync(ct, rejected);
            try
            {
                return await call(new MindbodyCall(_client, _settings.CurrentValue.SiteId!, auth, write ? NoRetry : null, ct));
            }
            catch (ApiException ex) when (attempt == 0 && !write && (int)ex.StatusCode is 401 or 403)
            {
                rejected = auth; // an expired or revoked token: ask for a new one once
                _logger.LogWarning("Studio refused the staff token ({Status}); reissuing", (int)ex.StatusCode);
            }
            catch (Exception ex) when (ex is SdkException or JsonException)
            {
                throw Translate(ex, write, what);
            }
        }
    }

    private Exception Translate(Exception ex, bool write, string? what)
    {
        switch (ex)
        {
            case ResponseDeserializationException rd when write && (int)rd.StatusCode is >= 200 and < 300:
                _logger.LogError("Studio answered a write with an unreadable success body");
                return new UnknownOutcomeException(what ?? "write", ex);

            case ApiException api:
                var status = (int)api.StatusCode;
                var code = ReadCode(api);
                _logger.LogWarning("Studio call failed: status {Status}, code {Code}", status, code);
                if (status is 401 or 403) return new StudioException(502, "The studio service is unavailable.", ex);
                if (status == 429) return new StudioException(503, "The studio service is busy; try again shortly.", ex);
                if (status >= 500)
                    return write ? new UnknownOutcomeException(what ?? "write", ex) : new StudioException(502, "The studio service is unavailable.", ex);
                if (status is >= 400 and < 500)
                    return new StudioException(status is 404 or 409 ? status : 400, $"The studio refused the request{(string.IsNullOrEmpty(code) ? "" : $" ({code})")}.", ex);
                return new StudioException(502, "The studio service returned a response that could not be processed.", ex);

            case SdkTimeoutException:
                _logger.LogError("Studio call timed out");
                return write ? new UnknownOutcomeException(what ?? "write", ex) : new StudioException(504, "The studio service did not answer in time.", ex);

            case SdkConnectionException:
                _logger.LogError("Studio call could not complete: connection failure");
                return write ? new UnknownOutcomeException(what ?? "write", ex) : new StudioException(502, "The studio service is unreachable.", ex);

            default: // AuthSchemeException, anything else the SDK raises
                _logger.LogError("Studio call failed: {Kind}", ex.GetType().Name);
                return new StudioException(502, "The studio service is unavailable.", ex);
        }
    }

    /// <summary>The provider's own error code (the one stable thing in its error body), never its message text.</summary>
    private static string? ReadCode(ApiException ex)
    {
        try
        {
            var raw = ex is ApiException<RawError> r ? r.Error.ReadAsString() : null;
            if (string.IsNullOrEmpty(raw)) return null;
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("Error", out var e) && e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String)
                return c.GetString();
        }
        catch (Exception) { /* the body is not JSON: no code */ }
        return null;
    }
}
