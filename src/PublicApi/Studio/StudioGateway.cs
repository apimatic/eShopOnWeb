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

public sealed record StudioCall(MindbodyPublicApiClient Client, string SiteId, string Authorization, RequestOptions? Options);

/// <summary>
/// The one place every Mindbody call goes through. Scoped: one instance per request, so the total time budget
/// (30s) is shared by all the SDK calls one request makes. Translates SDK failures into the API's own
/// outcomes: refusals (4xx), unknown outcomes (a write that may have landed) and 5xx.
/// </summary>
public sealed class StudioGateway
{
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StudioStaffToken _token;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StudioGateway> _logger;
    private DateTimeOffset _deadline = DateTimeOffset.UtcNow + RequestBudget;

    public StudioGateway(MindbodyPublicApiClient client, StudioStaffToken token,
        IOptionsMonitor<MindbodyOptions> options, ILogger<StudioGateway> logger)
    {
        _client = client;
        _token = token;
        _options = options;
        _logger = logger;
    }

    /// <summary>Gives the request a fresh, shorter budget, used to settle an unknown outcome after the first one ran out.</summary>
    public void GrantReconcileBudget() => _deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(12);

    public Task<T> ReadAsync<T>(Func<StudioCall, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(call, write: false, ct);

    /// <summary>A write: the SDK never resends it (MaxRetries 0); the caller's own retry is made safe by the claim and reconcile logic.</summary>
    public Task<T> WriteAsync<T>(Func<StudioCall, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(call, write: true, ct);

    private async Task<T> RunAsync<T>(Func<StudioCall, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var remaining = _deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw TimedOut(write, null);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(remaining);
            string? auth = null;
            try
            {
                auth = await _token.GetAsync(cts.Token);
                return await call(new StudioCall(_client, _options.CurrentValue.SiteId!, auth, write ? NoRetry : null), cts.Token);
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 401 && attempt == 0 && auth is not null)
            {
                // The staff token was rejected (expired / revoked): get a new one and send the call again.
                _logger.LogWarning("Studio rejected the staff token; re-issuing it");
                _token.Invalidate(auth);
            }
            catch (ApiException ex)
            {
                throw Translate(ex, write);
            }
            catch (SdkConnectionException ex)
            {
                throw TimedOut(write, ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Studio credentials are not usable");
                throw new StudioException(503, "The studio integration is not configured.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw TimedOut(write, null);
            }
        }
    }

    private Exception TimedOut(bool write, Exception? inner)
    {
        _logger.LogWarning(inner, "Studio did not answer in time ({Kind})", write ? "write" : "read");
        return write
            ? new StudioUnknownOutcomeException("The studio did not answer.", inner)
            : new StudioException(504, "The studio did not answer in time. Please try again.", TimeSpan.FromSeconds(2), inner);
    }

    private Exception Translate(ApiException ex, bool write)
    {
        var status = (int)ex.StatusCode;
        var (code, message) = ReadError(ex);
        _logger.LogWarning("Studio answered HTTP {Status} {Code} on {Method} {Path}", status, code, ex.Method, ex.RequestUri?.AbsolutePath);

        if (ex is ResponseDeserializationException || status >= 500 || status is 408 or 425 or 429)
        {
            // A 2xx we cannot read, or a failure on a write whose effect we cannot tell.
            if (write)
                return new StudioUnknownOutcomeException("The studio's answer could not be used.", ex);
            return new StudioException(status == 429 ? 503 : 502, "The studio is not available right now. Please try again.", TimeSpan.FromSeconds(2), ex);
        }

        if (status is 401 or 403)
            return new StudioException(502, "The studio rejected the integration's credentials or permissions: " + message, null, ex);

        var mapped = status == 404 ? 404 : status == 409 ? 409 : 400;
        return new StudioRefusedException(mapped, message, ex);
    }

    private static (string? Code, string Message) ReadError(ApiException ex)
    {
        string? body = null;
        if (ex is ApiException<RawError> raw)
        {
            try { body = raw.Error.ReadAsString(); } catch (Exception) { /* unreadable body: use the generic message */ }
        }

        try
        {
            if (body is not null)
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    var code = error.TryGetProperty("Code", out var c) ? c.ToString() : null;
                    var message = error.TryGetProperty("Message", out var m) ? m.ToString() : null;
                    if (!string.IsNullOrWhiteSpace(message))
                        return (code, message!);
                }
            }
        }
        catch (JsonException) { /* not JSON */ }

        return (null, "The studio rejected the request.");
    }
}
