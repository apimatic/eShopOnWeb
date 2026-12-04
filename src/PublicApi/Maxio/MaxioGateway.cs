using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place SDK failures become <see cref="BillingException"/>s, and the one place a total time budget is applied.
/// </summary>
public class MaxioGateway
{
    /// <summary>Total budget for one handler (all the SDK calls it makes).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    /// <summary>Runs a handler under the total budget, linked to the caller's cancellation.</summary>
    public async Task<T> BoundedAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> handler)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await handler(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    /// <summary>
    /// Calls Maxio. A Maxio refusal becomes a <see cref="BillingException"/> carrying Maxio's own reason.
    /// For a write, <paramref name="reconcile"/> re-reads Maxio when the connection failed after it may have acted:
    /// a non-null result means the write landed.
    /// </summary>
    public async Task<T> CallAsync<T>(Func<RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct,
        bool write = false, Func<CancellationToken, Task<T?>>? reconcile = null) where T : class
    {
        string? errorBody = null;
        var options = new RequestOptions
        {
            // PUT/DELETE writes could be resent by the SDK: the app settles state by re-reading instead.
            MaxRetries = write ? 0 : null,
            Hooks = new List<SdkHook>
            {
                SdkHook.OnResponse(async (response, _, token) =>
                {
                    if (!response.IsSuccessStatusCode && response.Content != null)
                    {
                        await response.Content.LoadIntoBufferAsync();
                        errorBody = await response.Content.ReadAsStringAsync(token);
                    }
                })
            }
        };

        try
        {
            return await call(options, ct);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogError(ex, "Maxio returned a 2xx body that could not be read ({Method} {Uri})", ex.Method, ex.RequestUri.AbsolutePath);
            if (write && reconcile != null)
            {
                var found = await TryReconcile(reconcile, ct);
                if (found != null) return found;
            }
            throw new BillingException(502, "The billing system returned a response that could not be processed.");
        }
        catch (ApiException ex)
        {
            throw Translate(ex, errorBody);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable or silent ({Method} {Uri})", ex.Method, ex.RequestUri.AbsolutePath);
            if (write && reconcile != null)
            {
                var found = await TryReconcile(reconcile, ct);
                if (found != null) return found;
                throw new BillingException(502, "The billing system did not answer and the outcome could not be confirmed; check the subscription before retrying.");
            }
            throw new BillingException(502, ex is SdkTimeoutException
                ? "The billing system did not answer in time."
                : "The billing system is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "The billing system is unavailable.");
        }
    }

    private async Task<T?> TryReconcile<T>(Func<CancellationToken, Task<T?>> reconcile, CancellationToken ct) where T : class
    {
        try
        {
            return await reconcile(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Reconciliation read after an unknown write outcome failed");
            return null;
        }
    }

    private BillingException Translate(ApiException ex, string? body)
    {
        int status = (int)ex.StatusCode;
        var reason = ExtractReason(body);
        if (status >= 500 || status is 401 or 403 or 429)
        {
            _logger.LogError("Maxio answered {Status} for {Method} {Uri}: {Body}", status, ex.Method, ex.RequestUri.AbsolutePath, body);
            return new BillingException(status == 429 ? 503 : 502, "The billing system is unavailable.", status, ex);
        }

        _logger.LogWarning("Maxio refused {Method} {Uri} with {Status}: {Body}", ex.Method, ex.RequestUri.AbsolutePath, status, body);
        int mapped = status switch
        {
            404 => 404,
            409 => 409,
            _ => 422,
        };
        var text = status == 404
            ? "Not found in the billing system." + (reason != null ? " " + reason : "")
            : "The billing system refused the request" + (reason != null ? ": " + reason : $" (HTTP {status}).");
        return new BillingException(mapped, text, status, ex);
    }

    private static string? ExtractReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var parts = new List<string>();
            Collect(doc.RootElement, parts, 0);
            return parts.Count == 0 ? null : string.Join("; ", parts.Take(5));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Collect(JsonElement el, List<string> parts, int depth)
    {
        if (depth > 4) return;
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                parts.Add(el.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray()) Collect(item, parts, depth + 1);
                break;
            case JsonValueKind.Object:
                foreach (var p in el.EnumerateObject())
                {
                    if (p.Name is "errors" or "error" or "message" || depth > 0) Collect(p.Value, parts, depth + 1);
                }
                break;
        }
    }
}
