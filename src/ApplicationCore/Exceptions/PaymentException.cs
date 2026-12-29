using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>A payment-domain failure with the HTTP status the API should answer with. Messages are caller-safe.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public PaymentException(int statusCode, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public static PaymentException NotFound(string what) => new(404, "not_found", $"{what} was not found.");
    public static PaymentException Conflict(string code, string message) => new(409, code, message);
    public static PaymentException BadRequest(string message) => new(400, "bad_request", message);
}
