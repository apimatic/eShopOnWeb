using System;
using System.Collections.Generic;
using System.Linq;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Converts the SDK's exception family into a caller-facing status and reason.
/// </summary>
public static class MaxioErrorMapper
{
    public static MaxioBillingException Map(Exception exception)
    {
        if (exception is MaxioBillingException billingException)
        {
            return billingException;
        }

        return exception switch
        {
            ApiException<CreateSubscriptionError> e => FromTyped(e, e.Error.TryGetErrorListResponse1(out var a) ? a.Errors : null),
            ApiException<UpdateSubscriptionError> e => FromTyped(e, e.Error.TryGetErrorListResponse1(out var b) ? b.Errors : null),
            ApiException<PauseSubscriptionError> e => FromTyped(e, e.Error.TryGetErrorListResponse1(out var c) ? c.Errors : null),
            ApiException<ResumeSubscriptionError> e => FromTyped(e, e.Error.TryGetErrorListResponse1(out var d) ? d.Errors : null),
            ApiException<ReactivateSubscriptionError> e => FromTyped(e, e.Error.TryGetErrorListResponse1(out var f) ? f.Errors : null),
            ApiException<MigrateSubscriptionProductError> e => FromTyped(e, e.Error.TryGetErrorListResponse1(out var g) ? g.Errors : null),
            ApiException<CreateProductFamilyError> e => FromTyped(e, e.Error.TryGetErrorListResponse1(out var h) ? h.Errors : null),
            ApiException<CreateProductError> e => FromTyped(e, e.Error.TryGetErrorListResponse1(out var i) ? i.Errors : null),
            ApiException<CreateCustomerError> e => FromTyped(e, DescribeCustomer(e.Error)),
            ApiException<CancelSubscriptionError> e => FromTyped(e, DescribeCancel(e.Error)),
            ApiException<CreateProductCurrencyPricesError> e => FromTyped(e, DescribeCurrency(e.Error)),
            ApiException<RawError> e => FromRaw(e),
            ResponseDeserializationException e => new MaxioBillingException(
                (int)e.StatusCode is >= 400 and < 500 ? (int)e.StatusCode : 502,
                "Maxio returned a response that could not be processed."),
            SdkTimeoutException => new MaxioBillingException(502, "Maxio did not respond in time."),
            SdkConnectionException => new MaxioBillingException(502, "Maxio could not be reached."),
            AuthSchemeException => new MaxioBillingException(502, "Maxio credentials are not configured."),
            _ => new MaxioBillingException(502, "The Maxio request failed.")
        };
    }

    private static MaxioBillingException FromTyped(ApiException exception, IReadOnlyList<string>? errors)
    {
        var status = MapStatus((int)exception.StatusCode);
        var message = errors is { Count: > 0 } ? string.Join("; ", errors) : exception.Message;
        return new MaxioBillingException(status, message);
    }

    private static MaxioBillingException FromRaw(ApiException<RawError> exception)
    {
        var status = MapStatus((int)exception.StatusCode);
        return new MaxioBillingException(status, DescribeRaw(exception.Error));
    }

    private static int MapStatus(int status) => status switch
    {
        401 or 403 or 429 => 502,
        >= 400 and < 500 => status,
        _ => 502
    };

    private static string DescribeRaw(RawError error)
    {
        try
        {
            var text = error.ReadAsString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return $"Maxio returned HTTP {(int)error.StatusCode}.";
            }

            return text.Length <= 1000 ? text : text[..1000];
        }
        catch
        {
            return $"Maxio returned HTTP {(int)error.StatusCode}.";
        }
    }

    private static IReadOnlyList<string>? DescribeCustomer(CreateCustomerError error)
    {
        if (error.TryGetCustomerErrorResponse1(out var body) && body.Errors is { } errors)
        {
            if (errors.TryGetListOfString(out var list))
            {
                return list;
            }

            if (errors.TryGetCustomerError(out var customerError)
                && !string.IsNullOrWhiteSpace(customerError.Customer))
            {
                return new[] { customerError.Customer };
            }
        }

        return null;
    }

    private static IReadOnlyList<string>? DescribeCancel(CancelSubscriptionError error)
    {
        if (error.TryGetCancelSubscriptionErrorResponse(out var body))
        {
            if (body.TryGetErrorListResponse1(out var list))
            {
                return list.Errors;
            }

            if (body.TryGetSingleErrorResponse1(out var single))
            {
                return new[] { single.Error };
            }
        }

        return null;
    }

    private static IReadOnlyList<string>? DescribeCurrency(CreateProductCurrencyPricesError error)
    {
        if (error.TryGetErrorArrayMapResponse1(out var body) && body.Errors is { } errors)
        {
            return errors.Select(pair => $"{pair.Key}: {pair.Value}").ToList();
        }

        return null;
    }
}
