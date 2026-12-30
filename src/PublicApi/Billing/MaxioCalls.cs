using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one boundary that turns Maxio SDK failures into <see cref="BillingException"/>s: a refusal the caller can
/// act on keeps its 4xx and Maxio's reason, a problem on our side (credentials, quota, outage) is 5xx.
/// Also bounds every call with a whole-call budget (the SDK's own timeout is per attempt).
/// </summary>
public static class MaxioCalls
{
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    public static async Task<T> Call<T, TErr>(Func<CancellationToken, Task<T>> call, Func<TErr, object?> body,
        ILogger logger, string operation, CancellationToken ct) where TErr : ApiError
    {
        try
        {
            return await Bounded(call, ct);
        }
        catch (ApiException<TErr> ex)
        {
            throw Translate((int)ex.StatusCode, Reason(body(ex.Error)) ?? RawReason(ex.Error), ex, logger, operation);
        }
        catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
        {
            throw TranslateCommon(ex, logger, operation);
        }
    }

    /// <summary>For operations whose error is <c>ApiException&lt;RawError&gt;</c> (no typed error body).</summary>
    public static async Task<T> CallRaw<T>(Func<CancellationToken, Task<T>> call, ILogger logger, string operation,
        CancellationToken ct)
    {
        try
        {
            return await Bounded(call, ct);
        }
        catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
        {
            throw TranslateCommon(ex, logger, operation);
        }
    }

    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SdkTimeoutException_(CallBudget);
        }
    }

    private sealed class SdkTimeoutException_ : Exception
    {
        public SdkTimeoutException_(TimeSpan t) : base($"no answer within {t}") { }
    }

    private static BillingException TranslateCommon(Exception ex, ILogger logger, string operation)
    {
        switch (ex)
        {
            case ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> raw:
                return Translate((int)raw.StatusCode, SafeRead(raw.Error), raw, logger, operation);
            case ResponseDeserializationException rde:
                logger.LogError(rde, "Maxio {Operation} returned an unreadable body (HTTP {Status})", operation, (int)rde.StatusCode);
                return Translate((int)rde.StatusCode, null, rde, logger, operation);
            case ApiException api:
                return Translate((int)api.StatusCode, null, api, logger, operation);
            case SdkTimeoutException or SdkTimeoutException_:
                logger.LogError(ex, "Maxio {Operation} timed out", operation);
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                logger.LogError(ex, "Maxio {Operation} could not be reached", operation);
                return new BillingException(502, "The billing system could not be reached.", ex);
            case AuthSchemeException:
                logger.LogError(ex, "Maxio credentials are missing or were not applied ({Operation})", operation);
                return new BillingException(502, "The billing system is not available.", ex);
            default:
                logger.LogError(ex, "Unexpected failure in Maxio {Operation}", operation);
                return new BillingException(500, "Unexpected billing failure.", ex);
        }
    }

    private static BillingException Translate(int status, string? reason, Exception ex, ILogger logger, string operation)
    {
        logger.LogWarning("Maxio {Operation} answered HTTP {Status}: {Reason}", operation, status, reason);
        switch (status)
        {
            case 401:
            case 403:
                return new BillingException(502, "The billing system is not available.", ex);
            case 429:
                return new BillingException(503, "The billing system is busy; try again shortly.", ex);
            case 404:
                return new BillingException(404, reason is { Length: > 0 } ? reason : "Not found.", ex);
            case >= 400 and < 500:
                return new BillingException(status == 400 ? 400 : 422,
                    reason is { Length: > 0 } ? reason : "The billing system refused the request.", ex);
            default:
                return new BillingException(502, "The billing system failed to process the request.", ex);
        }
    }

    private static string? RawReason(ApiError error) =>
        error.TryGetRawError(out var raw) ? SafeRead(raw) : null;

    private static string? SafeRead(MaxioAdvancedBilling.Core.ErrorResponse.RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? null : (text.Length > 500 ? text[..500] : text);
        }
        catch
        {
            return null;
        }
    }

    public static string? Reason(object? body)
    {
        switch (body)
        {
            case null:
                return null;
            case ErrorListResponseModel list:
                return string.Join("; ", list.Errors);
            default:
                try { return JsonSerializer.Serialize(body); }
                catch { return null; }
        }
    }
}
