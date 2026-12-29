using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A payment-flow failure with the HTTP status the caller should see. Messages are caller-safe.</summary>
public class PaymentApiException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public PaymentApiException(int statusCode, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public static PaymentApiException NotFound(string what) => new(404, "not_found", $"{what} was not found.");
    public static PaymentApiException Conflict(string code, string message) => new(409, code, message);
    public static PaymentApiException Invalid(string message) => new(400, "invalid_request", message);
}
