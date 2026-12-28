using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>A payment-flow failure with a caller-safe message and the HTTP status it should surface as.</summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string message, string? code = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string? Code { get; }

    public static PaymentException NotFound(string what) => new(404, $"{what} was not found.", "not_found");
    public static PaymentException Conflict(string message, string? code = null) => new(409, message, code ?? "conflict");
    public static PaymentException Invalid(string message, string? code = null) => new(400, message, code ?? "invalid_request");
    public static PaymentException Unprocessable(string message, string? code = null) => new(422, message, code ?? "unprocessable");
    public static PaymentException Upstream(string message, string? code = null, Exception? inner = null) => new(502, message, code ?? "paypal_error", inner);
}
