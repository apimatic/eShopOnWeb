using System;
using System.Linq;
using System.Net;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class BillingException : Exception
{
    public BillingException(int statusCode, string reason) : base(reason)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    public static BillingException Typed(ApiException exception, string? detail, string operation)
    {
        var reason = string.IsNullOrWhiteSpace(detail)
            ? $"{operation} failed with HTTP {(int)exception.StatusCode}."
            : $"{operation} failed: {detail}";

        return new BillingException(MapStatus(exception.StatusCode), reason);
    }

    public static BillingException From(SdkException exception, string operation)
    {
        if (exception is ResponseDeserializationException)
        {
            return new BillingException(422, $"{operation} failed: Maxio returned a response that could not be read.");
        }

        if (exception is ApiException<RawError> raw)
        {
            return new BillingException(
                MapStatus(raw.StatusCode),
                $"{operation} failed: {SafeBody(raw.Error)}");
        }

        if (exception is ApiException api)
        {
            return new BillingException(
                MapStatus(api.StatusCode),
                $"{operation} failed with HTTP {(int)api.StatusCode}.");
        }

        if (exception is SdkTimeoutException)
        {
            return new BillingException(422, $"{operation} failed: Maxio did not respond in time.");
        }

        if (exception is SdkConnectionException)
        {
            return new BillingException(422, $"{operation} failed: Maxio could not be reached.");
        }

        if (exception is AuthSchemeException)
        {
            return new BillingException(422, $"{operation} failed: Maxio credentials are missing or were rejected.");
        }

        return new BillingException(422, $"{operation} failed.");
    }

    public static int MapStatus(HttpStatusCode statusCode)
    {
        var status = (int)statusCode;

        if (status is 401 or 403 or 429)
        {
            return 422;
        }

        return status is >= 400 and < 500 ? status : 422;
    }

    public static string? JoinErrors(System.Collections.Generic.IEnumerable<string>? errors)
    {
        if (errors is null)
        {
            return null;
        }

        var text = string.Join("; ", errors.Where(error => !string.IsNullOrWhiteSpace(error)));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string SafeBody(RawError error)
    {
        try
        {
            var body = error.ReadAsString();
            if (string.IsNullOrWhiteSpace(body))
            {
                return $"HTTP {(int)error.StatusCode}";
            }

            return body.Length <= 500 ? body : body[..500];
        }
        catch
        {
            return $"HTTP {(int)error.StatusCode}";
        }
    }
}
