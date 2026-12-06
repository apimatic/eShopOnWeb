using System;
using System.Linq;
using System.Net;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one ladder that turns an SDK failure into the caller-facing status and a caller-safe reason.
/// </summary>
public static class MaxioErrors
{
    public static MaxioFailure Translate(SdkException ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                {
                    var status = (int)rde.StatusCode;
                    if (status is >= 200 and < 300)
                        return new MaxioFailure(502, "Maxio answered, but its answer could not be read; the outcome is unknown.", status, false, true, ex);
                    return FromProviderStatus(status, "Maxio refused the request.", ex);
                }
            case ApiException api:
                return FromProviderStatus((int)api.StatusCode, Describe(api), ex);
            case SdkTimeoutException:
                return new MaxioFailure(504, "Maxio did not answer in time.", null, true, false, ex);
            case SdkConnectionException:
                return new MaxioFailure(502, "Maxio could not be reached.", null, true, false, ex);
            case AuthSchemeException:
                return new MaxioFailure(502, "The billing provider is unavailable.", null, false, false, ex);
            default:
                return new MaxioFailure(502, "The billing provider is unavailable.", null, false, false, ex);
        }
    }

    private static MaxioFailure FromProviderStatus(int providerStatus, string reason, Exception ex)
    {
        // OUR credentials / OUR quota: the caller did nothing wrong and cannot fix it.
        if (providerStatus is 401 or 403)
            return new MaxioFailure(502, "The billing provider is unavailable.", providerStatus, false, false, ex);
        if (providerStatus == 429)
            return new MaxioFailure(503, "The billing provider is busy; try again shortly.", providerStatus, false, false, ex);
        if (providerStatus is >= 400 and < 500)
            return new MaxioFailure(providerStatus, reason, providerStatus, false, false, ex);
        return new MaxioFailure(502, "The billing provider failed.", providerStatus, false, false, ex);
    }

    private static string Describe(ApiException ex)
    {
        string text = ex switch
        {
            ApiException<RawError> e => Raw(e.Error),
            ApiException<CreateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
            ApiException<UpdateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
            ApiException<PauseSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
            ApiException<ResumeSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
            ApiException<ReactivateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
            ApiException<MigrateSubscriptionProductError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
            ApiException<CreateProductError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
            ApiException<CreateProductFamilyError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
            ApiException<CancelSubscriptionError> e => Cancel(e.Error),
            ApiException<CreateCustomerError> e => Customer(e.Error),
            ApiException<CreateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null, e.Error),
            ApiException<UpdateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null, e.Error),
            ApiException<ListProductsForProductFamilyError> e => e.Error.TryGetString(out var s) ? s : Raw(e.Error),
            ApiException<FindSubscriptionError> e => Raw(e.Error),
            _ => string.Empty,
        };
        text = text.Trim();
        if (text.Length > 500) text = text[..500];
        return text.Length == 0 ? $"Maxio refused the request (HTTP {(int)ex.StatusCode})." : $"Maxio refused the request: {text}";
    }

    private static string Raw(RawError e) => e.ReadAsString() ?? string.Empty;

    private static string Raw(ApiError e) => e.TryGetRawError(out var raw) ? Raw(raw) : string.Empty;

    private static string List(ErrorListResponse1? l, ApiError e) =>
        l is not null ? string.Join("; ", l.Errors) : Raw(e);

    private static string Cancel(CancelSubscriptionError e)
    {
        if (e.TryGetCancelSubscriptionErrorResponse(out var r))
        {
            if (r.TryGetErrorListResponse1(out var l)) return string.Join("; ", l.Errors);
            if (r.TryGetSingleErrorResponse1(out var s)) return s.Error ?? string.Empty;
            return string.Empty;
        }
        return Raw(e);
    }

    private static string Customer(CreateCustomerError e)
    {
        if (e.TryGetCustomerErrorResponse1(out var r) && r.Errors is { } errs)
        {
            if (errs.TryGetListOfString(out var l)) return string.Join("; ", l);
            if (errs.TryGetCustomerError(out var c)) return c.Customer ?? string.Empty;
            return string.Empty;
        }
        return Raw(e);
    }

    private static string Map(ErrorArrayMapResponse1? m, ApiError e)
    {
        if (m?.Errors is null) return Raw(e);
        return string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));
    }
}
