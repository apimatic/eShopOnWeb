using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// The one boundary between the app and Maxio: bounds the whole call and turns every
/// failure into a caller-safe 4xx/5xx with a reason.
/// </summary>
public class MaxioGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(40);
    private readonly ILogger<MaxioGateway> _logger;
    private string? _lastErrorBody;

    public MaxioAdvancedBillingClient Client { get; }

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    /// <summary>The caller identity: the JWT name claim (the only identity claim the project issues).</summary>
    public static string? CallerOf(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    public static IResult NotFound() => Error(404, "Subscription not found.");

    /// <summary>Per-call options. Writes are never resent by the SDK.</summary>
    public RequestOptions Opts(bool write) => new()
    {
        MaxRetries = write ? 0 : null,
        Hooks = new[]
        {
            SdkHook.OnResponse(async (HttpResponseMessage res, HookContext _, CancellationToken ct) =>
            {
                if (!res.IsSuccessStatusCode && res.Content != null)
                {
                    await res.Content.LoadIntoBufferAsync();
                    _lastErrorBody = await res.Content.ReadAsStringAsync(ct);
                }
            })
        }
    };

    /// <summary>
    /// Runs the action under a total budget. <paramref name="settle"/> runs when a write's connection
    /// failed after Maxio may have acted: it re-reads provider state and returns the settled result,
    /// or null while the outcome is still unknown.
    /// </summary>
    public async Task<IResult> RunAsync(string operation, CancellationToken requestAborted,
        Func<CancellationToken, Task<IResult>> action,
        Func<CancellationToken, Task<IResult?>>? settle = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        try
        {
            return await action(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Operation} exceeded the call budget", operation);
            return await SettleOrUnknown(operation, settle, requestAborted, 504, "Maxio did not answer in time.");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            return await SettleOrUnknown(operation, settle, requestAborted, 504, "Maxio did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} connection failure", operation);
            return await SettleOrUnknown(operation, settle, requestAborted, 503, "Maxio is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: our credential is missing or could not be applied", operation);
            return Error(502, "The billing provider is unavailable.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: unreadable response ({Status})", operation, (int)ex.StatusCode);
            // an unreadable error body still means the provider refused: keep the status
            return (int)ex.StatusCode is >= 400 and < 500
                ? MapStatus(operation, (int)ex.StatusCode)
                : Error(502, "The billing provider returned a response that could not be processed.");
        }
        catch (ApiException ex)
        {
            return MapStatus(operation, (int)ex.StatusCode);
        }
    }

    private async Task<IResult> SettleOrUnknown(string operation, Func<CancellationToken, Task<IResult?>>? settle,
        CancellationToken ct, int status, string message)
    {
        if (settle == null) return Error(status, message);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var settled = await settle(cts.Token);
            if (settled != null) return settled;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Maxio {Operation}: could not settle the outcome", operation);
        }
        return Error(status, message + " The outcome of the request is unknown; check the subscription before retrying.");
    }

    private IResult MapStatus(string operation, int status)
    {
        var reason = ExtractReason(_lastErrorBody);
        _logger.LogWarning("Maxio {Operation} refused with {Status}: {Reason}", operation, status, reason ?? "(no detail)");
        return status switch
        {
            404 => Error(404, reason ?? "Not found."),
            422 => Error(422, reason ?? "The billing provider refused the request."),
            400 => Error(400, reason ?? "The billing provider rejected the request."),
            409 => Error(409, reason ?? "Conflict."),
            // our credential or our quota, not the caller's
            401 or 403 => Error(502, "The billing provider is unavailable."),
            429 => Error(503, "The billing provider is busy; try again later."),
            >= 400 and < 500 => Error(status, reason ?? "The billing provider refused the request."),
            _ => Error(502, "The billing provider failed.")
        };
    }

    internal static string? ExtractReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var parts = new List<string>();
            void Walk(JsonElement e)
            {
                switch (e.ValueKind)
                {
                    case JsonValueKind.String: parts.Add(e.GetString()!); break;
                    case JsonValueKind.Array: foreach (var i in e.EnumerateArray()) Walk(i); break;
                    case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) Walk(p.Value); break;
                }
            }
            Walk(doc.RootElement);
            return parts.Count == 0 ? null : string.Join("; ", parts.Distinct());
        }
        catch (JsonException)
        {
            return null; // not JSON (a proxy page, say): never echo it
        }
    }

    /// <summary>
    /// Reads the subscription and answers whether it is the caller's own. Someone else's and
    /// non-existent give the same answer (null) so ids cannot be probed.
    /// </summary>
    public async Task<Subscription?> ReadOwnedAsync(int subscriptionId, string caller, CancellationToken ct)
    {
        try
        {
            var resp = await Client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, Opts(false), ct);
            var sub = resp?.Subscription;
            if (sub == null) throw new InvalidOperationException("Maxio returned no subscription.");
            return string.Equals(sub.Customer?.Reference, caller, StringComparison.Ordinal) ? sub : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
