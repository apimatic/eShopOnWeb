using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioFailureMapper
{
    public static SubscriptionBillingException Map(Exception exception)
    {
        return exception switch
        {
            SubscriptionBillingException billingException => billingException,
            ApiException<RawError> rawException => FromProviderStatus(
                rawException.StatusCode,
                null,
                null,
                rawException),
            ResponseDeserializationException deserializationException => FromDeserialization(deserializationException),
            AuthSchemeException authException => new SubscriptionBillingException(
                SubscriptionFailureKind.ProviderUnavailable,
                "The billing provider credentials are not configured correctly.",
                innerException: authException),
            SdkTimeoutException timeoutException => new SubscriptionBillingException(
                SubscriptionFailureKind.Timeout,
                "The billing provider did not respond in time.",
                innerException: timeoutException),
            SdkConnectionException connectionException => new SubscriptionBillingException(
                SubscriptionFailureKind.ProviderUnavailable,
                "The billing provider could not be reached.",
                innerException: connectionException),
            _ => new SubscriptionBillingException(
                SubscriptionFailureKind.ProviderUnavailable,
                "The billing provider could not complete the request.",
                innerException: exception)
        };
    }

    public static SubscriptionBillingException FromDeserialization(ResponseDeserializationException exception)
    {
        var statusCode = (int)exception.StatusCode;
        if (statusCode >= 200 && statusCode < 300)
        {
            return new SubscriptionBillingException(
                SubscriptionFailureKind.UnknownOutcome,
                "The billing provider returned a response that could not be read.",
                exception.StatusCode,
                innerException: exception);
        }

        return FromProviderStatus(exception.StatusCode, null, null, exception);
    }

    public static SubscriptionBillingException FromProviderStatus(
        HttpStatusCode statusCode,
        string? message,
        IReadOnlyList<string>? errors,
        Exception? innerException = null)
    {
        var numericStatus = (int)statusCode;
        var errorList = errors is { Count: > 0 } ? errors : null;

        if (numericStatus is 401 or 403)
        {
            return new SubscriptionBillingException(
                SubscriptionFailureKind.ProviderUnavailable,
                "The billing provider rejected the application's credentials.",
                statusCode,
                errorList,
                innerException);
        }

        if (numericStatus == 429)
        {
            return new SubscriptionBillingException(
                SubscriptionFailureKind.ProviderUnavailable,
                "The billing provider is rate limiting requests. Please try again later.",
                statusCode,
                errorList,
                innerException);
        }

        if (numericStatus is >= 400 and < 500)
        {
            var detail = errorList is not null
                ? string.Join("; ", errorList)
                : !string.IsNullOrWhiteSpace(message)
                    ? message!
                    : "The billing provider rejected the request.";
            return new SubscriptionBillingException(
                SubscriptionFailureKind.ProviderRejected,
                detail,
                statusCode,
                errorList,
                innerException);
        }

        return new SubscriptionBillingException(
            SubscriptionFailureKind.ProviderUnavailable,
            "The billing provider is unavailable or returned an error.",
            statusCode,
            errorList,
            innerException);
    }

    public static string? ExtractCustomerError(CreateCustomerError error)
    {
        if (!error.TryGetCustomerErrorResponseModel(out var model) || model.Errors is null)
        {
            return null;
        }

        return model.Errors.Match(
            onCustomerError: customerError => customerError.Customer,
            onListOfString: list => string.Join("; ", list),
            otherwise: _ => null);
    }

    public static IReadOnlyList<string>? ExtractSubscriptionErrors(CreateSubscriptionError error)
    {
        if (!error.TryGetErrorListResponseModel(out var model) || model.Errors.Count == 0)
        {
            return null;
        }

        return model.Errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToArray();
    }

    public static string? ExtractProductFamilyError(ListProductsForProductFamilyError error)
    {
        return error.TryGetString(out var message) ? message : null;
    }
}
