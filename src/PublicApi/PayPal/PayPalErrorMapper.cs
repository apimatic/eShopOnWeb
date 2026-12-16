using System;
using System.Linq;
using System.Net;
using Microsoft.eShopWeb.PublicApi.Errors;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class PayPalErrorMapper
{
    public static AppProviderException FromError(string operation, Error error, int statusCode)
    {
        var issues = error.Details is null
            ? string.Empty
            : " Issues: " + string.Join("; ", error.Details.Select(d => $"{d.Field ?? d.Location}:{d.Issue}"));
        var message = $"{operation} failed: PayPal returned {statusCode} {error.Name}: {error.Message}. DebugId={error.DebugId}.{issues}";
        return new AppProviderException(message, error.Name, statusCode, error.DebugId);
    }

    public static AppProviderException FromErrorPaymentMethodTokens(string operation, ErrorPaymentMethodTokens error, int statusCode)
    {
        var issues = error.Details is null
            ? string.Empty
            : " Issues: " + string.Join("; ", error.Details.Select(d => $"{d.Field ?? d.Location}:{d.Issue}"));
        var message = $"{operation} failed: PayPal returned {statusCode} {error.Name}: {error.Message}. DebugId={error.DebugId}.{issues}";
        return new AppProviderException(message, error.Name, statusCode, error.DebugId);
    }

    public static AppProviderException FromRaw(string operation, RawError raw)
    {
        var status = (int)raw.StatusCode;
        var message = $"{operation} failed: PayPal returned {status}.";
        return new AppProviderException(message, "paypal_error", status);
    }

    public static AppProviderException FromTransport(string operation, Exception exception)
    {
        if (exception is SdkTimeoutException timeout)
        {
            return new AppProviderException($"{operation} failed: PayPal did not answer within {timeout.Timeout}.", "paypal_timeout", null);
        }

        if (exception is ResponseDeserializationException deserialization)
        {
            var status = (int)deserialization.StatusCode;
            return new AppProviderException($"{operation} failed: PayPal returned an unreadable response (HTTP {status}).", "paypal_unreadable_response", status);
        }

        if (exception is AuthSchemeException auth)
        {
            return new AppProviderException($"{operation} failed: PayPal credentials are missing or were rejected.", "paypal_auth_failed", null);
        }

        return new AppProviderException($"{operation} failed: PayPal could not be reached.", "paypal_unreachable", null);
    }

    public static bool IsUnknownWriteFailure(Exception exception) =>
        exception is SdkConnectionException
            or SdkTimeoutException
            or ResponseDeserializationException { StatusCode: HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted or HttpStatusCode.NoContent };
}
