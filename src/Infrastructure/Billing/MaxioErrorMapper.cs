using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal static class MaxioErrorMapper
{
    public static BillingProviderException FromApiException(
        ApiException exception,
        string callerSafeMessage)
    {
        var statusCode = (int)exception.StatusCode;
        return statusCode switch
        {
            (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden =>
                new BillingProviderException(
                    BillingFailureKind.Provider,
                    "Billing provider authentication failed.",
                    statusCode,
                    exception),
            (int)HttpStatusCode.TooManyRequests =>
                new BillingProviderException(
                    BillingFailureKind.Unavailable,
                    "The billing provider is temporarily unavailable.",
                    statusCode,
                    exception),
            >= 500 =>
                new BillingProviderException(
                    BillingFailureKind.Provider,
                    "The billing provider is temporarily unavailable.",
                    statusCode,
                    exception),
            _ =>
                new BillingProviderException(
                    BillingFailureKind.Provider,
                    callerSafeMessage,
                    statusCode,
                    exception)
        };
    }

    public static BillingProviderException Validation(IEnumerable<string?> errors)
    {
        var details = string.Join(
            "; ",
            errors
                .Where(error => !string.IsNullOrWhiteSpace(error))
                .Select(error => error!.Trim()))
            .Trim();

        if (details.Length > 500)
        {
            details = details[..500];
        }

        var message = string.IsNullOrWhiteSpace(details)
            ? "The billing provider rejected the request."
            : $"The billing provider rejected the request: {details}";

        return new BillingProviderException(
            BillingFailureKind.Validation,
            message,
            (int)HttpStatusCode.UnprocessableEntity);
    }
}