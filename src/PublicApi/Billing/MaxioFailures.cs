using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place SDK exceptions become <see cref="BillingException"/>. Every operation's concrete error
/// type has its own arm, so the typed error bodies are read where their type is known (Case A), and the
/// raw, deserialization, transport, timeout and credential failures share one ladder.
/// </summary>
internal static class MaxioFailures
{
    /// <summary>True for the failures after which a write may or may not have landed at Maxio.</summary>
    public static bool IsAmbiguousOrRefusal(Exception ex) => ex switch
    {
        AuthSchemeException => false,                 // nothing was sent
        SdkException => true,                          // connection / timeout / any provider answer
        OperationCanceledException => true,            // our call budget ran out mid-write
        _ => false,
    };

    public static BillingException Translate(Exception ex, string operation, ILogger logger)
    {
        switch (ex)
        {
            case BillingException billing:
                return billing;

            // ---- Case A: typed error bodies, one arm per operation in scope --------------------------
            case ApiException<ListProductsForProductFamilyError> e:
                return FromStatus(e, operation, logger, e.Error.Match(
                    onString: text => new[] { text },
                    otherwise: raw => ReadRawErrors(raw)));

            case ApiException<CreateCustomerError> e:
                return FromStatus(e, operation, logger, e.Error.Match(
                    onCustomerErrorResponseModel: body => CustomerErrors(body),
                    otherwise: raw => ReadRawErrors(raw)));

            case ApiException<CreateSubscriptionError> e:
                return FromStatus(e, operation, logger, e.Error.Match(
                    onErrorListResponseModel: body => body.Errors,
                    otherwise: raw => ReadRawErrors(raw)));

            case ApiException<MigrateSubscriptionProductError> e:
                return FromStatus(e, operation, logger, e.Error.Match(
                    onErrorListResponseModel: body => body.Errors,
                    otherwise: raw => ReadRawErrors(raw)));

            case ApiException<CancelSubscriptionError> e:
                return FromStatus(e, operation, logger, e.Error.Match(
                    onCancelSubscriptionErrorResponse: body => CancelErrors(body),
                    onNoContent: _ => Array.Empty<string>(),
                    otherwise: raw => ReadRawErrors(raw)));

            // ---- Case B: raw error bodies -------------------------------------------------------------
            case ApiException<RawError> e:
                return FromStatus(e, operation, logger, ReadRawErrors(e.Error));

            // ---- The server answered, but the body did not match the declared type -------------------
            case ResponseDeserializationException e:
                logger.LogError(e, "Maxio {Operation} returned an unreadable body (HTTP {Status}, target {Target})",
                    operation, (int)e.StatusCode, e.TargetType.Name);
                return (int)e.StatusCode is >= 200 and < 300
                    ? new BillingException(BillingErrorKind.ProviderUnavailable,
                        "The billing provider returned a response that could not be processed.", null, e.StatusCode, e)
                    : FromStatus(e, operation, logger, Array.Empty<string>());

            // ---- No usable answer -----------------------------------------------------------------------
            case SdkTimeoutException e:
                logger.LogError(e, "Maxio {Operation} timed out after {Timeout}", operation, e.Timeout);
                return new BillingException(BillingErrorKind.ProviderTimeout,
                    "The billing provider did not answer in time. It is safe to retry this request.", innerException: e);

            case SdkConnectionException e:
                logger.LogError(e, "Maxio {Operation} could not be reached", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider could not be reached. It is safe to retry this request.", innerException: e);

            case AuthSchemeException e:
                logger.LogCritical(e, "Maxio {Operation} has no usable credentials configured", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider is currently unavailable.", innerException: e);

            case OperationCanceledException e:
                logger.LogError(e, "Maxio {Operation} exceeded the request budget", operation);
                return new BillingException(BillingErrorKind.ProviderTimeout,
                    "The billing provider did not answer in time. It is safe to retry this request.", innerException: e);

            default:
                logger.LogError(ex, "Unexpected failure during Maxio {Operation}", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider is currently unavailable.", innerException: ex);
        }
    }

    private static BillingException FromStatus(ApiException e, string operation, ILogger logger,
        IReadOnlyList<string> providerErrors)
    {
        var status = (int)e.StatusCode;
        var detail = providerErrors.Count > 0 ? string.Join("; ", providerErrors) : null;

        // OUR credentials or OUR quota: the caller did nothing wrong and cannot fix it.
        if (status is 401 or 403)
        {
            logger.LogCritical("Maxio {Operation} rejected our credentials (HTTP {Status}): {Errors}", operation, status, detail);
            return new BillingException(BillingErrorKind.ProviderUnavailable,
                "The billing provider is currently unavailable.", providerErrors: null, e.StatusCode, e);
        }
        if (status == 429)
        {
            logger.LogWarning("Maxio {Operation} rate-limited this shop (HTTP 429): {Errors}", operation, detail);
            return new BillingException(BillingErrorKind.RateLimited,
                "The billing provider is busy. Please retry shortly.", providerErrors: null, e.StatusCode, e);
        }
        if (status == 404)
        {
            logger.LogWarning("Maxio {Operation} answered 404: {Errors}", operation, detail);
            return new BillingException(BillingErrorKind.NotFound, "The requested billing record was not found.",
                providerErrors, e.StatusCode, e);
        }
        // The provider rejected the request itself — the caller can act on the reason.
        if (status is >= 400 and < 500)
        {
            logger.LogWarning("Maxio {Operation} refused the request (HTTP {Status}): {Errors}", operation, status, detail);
            return new BillingException(BillingErrorKind.Rejected,
                detail is null ? "The billing provider refused the request." : $"The billing provider refused the request: {detail}",
                providerErrors, e.StatusCode, e);
        }

        logger.LogError("Maxio {Operation} failed (HTTP {Status}): {Errors}", operation, status, detail);
        return new BillingException(BillingErrorKind.ProviderUnavailable,
            "The billing provider is currently unavailable. It is safe to retry this request.", null, e.StatusCode, e);
    }

    private static IReadOnlyList<string> CustomerErrors(CustomerErrorResponseModel body)
    {
        if (body.Errors is null) return Array.Empty<string>();
        return body.Errors.Match(
            onCustomerError: ce => ce.Customer is { Length: > 0 } c ? new[] { c } : Array.Empty<string>(),
            onListOfString: list => list,
            otherwise: unknown => new[] { unknown.ToString() });
    }

    private static IReadOnlyList<string> CancelErrors(CancelSubscriptionErrorResponse body) =>
        body.Match(
            onErrorListResponseModel: list => list.Errors,
            onSingleErrorResponseModel: single => new[] { single.Error },
            otherwise: unknown => new[] { unknown.ToString() });

    /// <summary>
    /// Best-effort read of Maxio's usual <c>{"errors": [...]}</c> / <c>{"error": "..."}</c> shapes from a raw body.
    /// A body that is not JSON (a gateway page, say) yields nothing rather than leaking markup.
    /// </summary>
    private static IReadOnlyList<string> ReadRawErrors(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Array.Empty<string>();
            if (root.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                    return errors.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.ToString()).ToArray();
                if (errors.ValueKind == JsonValueKind.Object)
                    return errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToArray();
                if (errors.ValueKind == JsonValueKind.String)
                    return new[] { errors.GetString()! };
            }
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                return new[] { error.GetString()! };
        }
        catch (JsonException)
        {
            // Not JSON — nothing caller-safe to extract.
        }
        return Array.Empty<string>();
    }
}
