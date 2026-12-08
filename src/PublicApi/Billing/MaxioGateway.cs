using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that fronts the SDK: it bounds every operation by a single deadline, turns every SDK failure
/// into a <see cref="BillingException"/> and settles the outcome of a write whose connection failed.
/// </summary>
public class MaxioGateway
{
    /// <summary>Writes are never resent by the SDK (a resend could charge or change twice); reads keep retries.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    /// <summary>
    /// Runs <paramref name="work"/> under one deadline linked to the caller's cancellation; every SDK call the
    /// work makes (re-reads included) must use the token it is given.
    /// </summary>
    public async Task<T> BoundedAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(MaxioSettings.RequestBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing system did not answer in time.");
        }
    }

    /// <summary>
    /// Calls the SDK. <typeparamref name="TError"/> is the operation's error type (RawError for a Case-B
    /// operation); <paramref name="detail"/> reads the reason out of it. For a write pass <paramref name="reconcile"/>:
    /// when the connection fails the call may still have landed, so it re-reads and returns the match (or null).
    /// </summary>
    public async Task<T> CallAsync<T, TError>(
        string operation,
        Func<CancellationToken, Task<T>> call,
        Func<TError, string> detail,
        CancellationToken ct,
        Func<CancellationToken, Task<T?>>? reconcile = null,
        Func<Task>? markUnknown = null)
        where T : class
        where TError : class
    {
        try
        {
            return await call(ct);
        }
        catch (ApiException<TError> ex)
        {
            throw Map(operation, ex.StatusCode, SafeDetail(detail, ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300 && reconcile != null)
                return await SettleAsync(operation, reconcile, markUnknown, ex, ct);
            throw Map(operation, ex.StatusCode, "unreadable answer", ex);
        }
        catch (ApiException ex)
        {
            throw Map(operation, ex.StatusCode, "unexpected answer", ex);
        }
        catch (SdkConnectionException ex)
        {
            if (reconcile != null)
                return await SettleAsync(operation, reconcile, markUnknown, ex, ct);
            _logger.LogError(ex, "Maxio {Operation} failed: no usable response", operation);
            throw new BillingException(ex is SdkTimeoutException ? 504 : 502, "Billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or rejected", operation);
            throw new BillingException(502, "Billing system is unavailable.", ex);
        }
    }

    /// <summary>Same as <see cref="CallAsync{T,TError}"/> for a Case-B operation (RawError).</summary>
    public Task<T> CallRawAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct,
        Func<CancellationToken, Task<T?>>? reconcile = null, Func<Task>? markUnknown = null) where T : class =>
        CallAsync<T, RawError>(operation, call, Describe, ct, reconcile, markUnknown);

    public static string Describe(RawError raw)
    {
        var text = raw.ReadAsString();
        return text.Length > 300 ? text[..300] : text;
    }

    public static string Join(System.Collections.Generic.IEnumerable<string>? errors) =>
        errors == null ? string.Empty : string.Join("; ", errors);

    /// <summary>Flattens {"errors": {"field": ["msg", ...]}} into "field: msg; ..." (duplicates removed).</summary>
    public static string FlatMap(System.Collections.Generic.IReadOnlyDictionary<string, JsonElement>? errors)
    {
        if (errors == null) return string.Empty;
        var parts = new System.Collections.Generic.List<string>();
        foreach (var (field, value) in errors)
        {
            var messages = value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Select(x => x.ToString()).Distinct()
                : new[] { value.ToString() };
            parts.Add($"{field}: {string.Join(" ", messages)}");
        }
        return string.Join("; ", parts);
    }

    public static string Json(object? body) => body == null ? string.Empty : JsonSerializer.Serialize(body);

    private async Task<T> SettleAsync<T>(string operation, Func<CancellationToken, Task<T?>> reconcile,
        Func<Task>? markUnknown, Exception cause, CancellationToken ct) where T : class
    {
        _logger.LogWarning(cause, "Maxio {Operation}: outcome unknown, re-reading", operation);
        try
        {
            var found = await reconcile(ct);
            if (found != null) return found;
        }
        catch (BillingException) { /* the re-read failed too: still unknown */ }
        catch (OperationCanceledException) { /* deadline: still unknown */ }

        if (markUnknown != null) await markUnknown();
        throw new BillingException(503,
            "The billing system did not confirm the change; its outcome is unknown. Check the subscription before retrying.", cause);
    }

    private BillingException Map(string operation, HttpStatusCode status, string reason, Exception ex)
    {
        var code = (int)status;
        _logger.LogWarning(ex, "Maxio {Operation} answered {Status}: {Reason}", operation, code, reason);
        // our credentials / our quota: not the caller's fault
        if (code is 401 or 403) return new BillingException(502, "Billing system is unavailable.", ex);
        if (code == 429) return new BillingException(503, "Billing system is busy, try again later.", ex);
        if (code == 404) return new BillingException(404, "Not found in the billing system" + Suffix(reason), ex);
        if (code == 422 || code == 400) return new BillingException(422, "The billing system refused the request" + Suffix(reason), ex);
        if (code is >= 400 and < 500) return new BillingException(409, "The billing system refused the request" + Suffix(reason), ex);
        return new BillingException(502, "Billing system error.", ex);
    }

    private static string Suffix(string reason) => string.IsNullOrWhiteSpace(reason) ? "." : ": " + reason;

    private static string SafeDetail<TError>(Func<TError, string> detail, TError error)
    {
        try { return detail(error); }
        catch (Exception) { return string.Empty; }
    }
}
