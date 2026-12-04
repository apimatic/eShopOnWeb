using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place SDK calls run: applies the per-request time budget and converts every SDK failure into a
/// <see cref="BillingException"/> (4xx with Maxio's reason for refusals, 5xx for our/transport faults).
/// </summary>
public class MaxioGateway
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    public async Task<T> RunAsync<T>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var holder = new MaxioErrorBody();
        MaxioErrorBody.Current.Value = holder;
        try
        {
            return await call(Client, cts.Token);
        }
        catch (ApiException ex)
        {
            // ApiException<TError> and ResponseDeserializationException both land here.
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
            {
                _logger.LogError(ex, "Maxio returned an unreadable success body for {Method} {Path}", ex.Method, ex.RequestUri?.AbsolutePath);
                throw new BillingUnknownOutcomeException("Maxio answered but its response could not be read; the outcome is unknown.", ex);
            }
            var reason = ExtractReason(holder.Body);
            _logger.LogWarning("Maxio refused {Method} {Path} with {Status}: {Reason}", ex.Method, ex.RequestUri?.AbsolutePath, status, reason);
            throw status switch
            {
                401 or 403 => new BillingException(502, "The billing provider is unavailable.", ex),
                429 => new BillingException(503, "The billing provider is busy; try again shortly.", ex),
                >= 400 and < 500 => new BillingException(status, reason ?? $"Maxio refused the request ({status}).", ex),
                _ => new BillingException(502, "The billing provider failed to process the request.", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingUnknownOutcomeException("The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingUnknownOutcomeException("The billing provider could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable");
            throw new BillingException(503, "The billing provider is not configured.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingUnknownOutcomeException("The billing call exceeded its time budget.");
        }
    }

    public async Task RunAsync(Func<MaxioAdvancedBillingClient, CancellationToken, Task> call, CancellationToken ct) =>
        await RunAsync<bool>(async (c, t) => { await call(c, t); return true; }, ct);

    /// <summary>Pulls a short reason out of a Maxio error body ({"errors":[..]}, {"errors":{"f":[..]}}, {"error":".."}).</summary>
    public static string? ExtractReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var parts = new List<string>();
            Collect(doc.RootElement, parts, null);
            if (parts.Count > 0)
            {
                var s = string.Join("; ", parts);
                return s.Length <= 400 ? s : s[..400];
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static void Collect(JsonElement el, List<string> parts, string? prefix)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                parts.Add(prefix is null ? el.GetString()! : $"{prefix}: {el.GetString()}");
                break;
            case JsonValueKind.Array:
                foreach (var i in el.EnumerateArray()) Collect(i, parts, prefix);
                break;
            case JsonValueKind.Object:
                foreach (var p in el.EnumerateObject())
                {
                    var isWrapper = p.Name is "errors" or "error" or "message";
                    Collect(p.Value, parts, isWrapper ? prefix : p.Name);
                }
                break;
        }
    }
}
