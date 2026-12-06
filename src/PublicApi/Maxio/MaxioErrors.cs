using System;
using System.Net;
using System.Text.Json;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Turns everything the Maxio SDK can throw into a <see cref="BillingException"/> (one ladder, used by every call).</summary>
public static class MaxioErrors
{
    public static BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case BillingException b:
                return b;
            case ApiException api:
                return FromApi(api);
            case SdkTimeoutException:
                return new BillingException(504, "Maxio did not answer in time; the outcome is unknown.", ex);
            case SdkConnectionException:
                return new BillingException(502, "Maxio could not be reached; the outcome is unknown.", ex);
            case AuthSchemeException:
                return new BillingException(502, "The billing system credentials are missing or were refused.", ex);
            default:
                throw ex is OperationCanceledException ? ex : new BillingException(502, "Unexpected billing system failure.", ex);
        }
    }

    /// <summary>True when the failure leaves it unknown whether the write reached Maxio.</summary>
    public static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException
        || (ex is ResponseDeserializationException r && (int)r.StatusCode / 100 == 2);

    private static BillingException FromApi(ApiException api)
    {
        var status = (int)api.StatusCode;
        if (api is ResponseDeserializationException)
            return status / 100 == 2
                ? new BillingException(502, "Maxio answered with a response that could not be processed.", api)
                : status == 404
                    ? new BillingException(404, "Not found in the billing system.", api)
                    : status == 422
                        ? new BillingException(422, "The billing system refused the request.", api)
                        : new BillingException(502, "The billing system failed to process the request.", api);

        var detail = Describe(api);
        return status switch
        {
            404 => new BillingException(404, detail ?? "Not found in the billing system.", api),
            422 => new BillingException(422, detail ?? "The billing system refused the request.", api),
            401 or 403 => new BillingException(502, "The billing system refused our credentials.", api),
            429 => new BillingException(503, "The billing system is rate limiting requests; try again shortly.", api),
            _ => new BillingException(502, "The billing system failed to process the request.", api),
        };
    }

    // The typed bodies live on the concrete {Operation}Error, so each one is read where its type is known.
    private static string? Describe(ApiException api)
    {
        object? body = api switch
        {
            ApiException<RawError> e => RawText(e.Error),
            ApiException<CreateProductError> e => Typed(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<CreateProductFamilyError> e => Typed(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<CreateCustomerError> e => Typed(e.Error.TryGetCustomerErrorResponse1(out var b) ? b : null, e.Error),
            ApiException<CreateSubscriptionError> e => Typed(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<UpdateSubscriptionError> e => Typed(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<PauseSubscriptionError> e => Typed(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<ResumeSubscriptionError> e => Typed(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<ReactivateSubscriptionError> e => Typed(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<CancelSubscriptionError> e => Typed(e.Error.TryGetCancelSubscriptionErrorResponse(out var b) ? b : null, e.Error),
            ApiException<CreateProductCurrencyPricesError> e => Typed(e.Error.TryGetErrorArrayMapResponse1(out var b) ? b : null, e.Error),
            ApiException<UpdateProductCurrencyPricesError> e => Typed(e.Error.TryGetErrorArrayMapResponse1(out var b) ? b : null, e.Error),
            ApiException<FindSubscriptionError> e => Typed(null, e.Error),
            _ => null,
        };
        var text = body as string;
        if (string.IsNullOrWhiteSpace(text)) return null;
        return text!.Length > 500 ? text[..500] : text;
    }

    private static string? Typed(object? typedBody, ApiError error)
    {
        if (typedBody is not null)
        {
            try { return "Maxio: " + JsonSerializer.Serialize(typedBody, typedBody.GetType()); }
            catch (Exception) { /* fall through */ }
        }
        return error.TryGetRawError(out var raw) ? RawText(raw) : null;
    }

    private static string? RawText(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(s) ? null : "Maxio: " + s;
        }
        catch (Exception) { return null; }
    }
}
