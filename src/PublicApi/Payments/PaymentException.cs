using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure with a caller-safe message and the HTTP status it should surface as. Never carries card data.</summary>
public class PaymentException : Exception
{
    public HttpStatusCode Status { get; }
    public string Code { get; }

    public PaymentException(HttpStatusCode status, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
    }

    public static PaymentException NotFound(string what) => new(HttpStatusCode.NotFound, "NOT_FOUND", $"{what} was not found.");
    public static PaymentException Conflict(string code, string message) => new(HttpStatusCode.Conflict, code, message);
    public static PaymentException Invalid(string message) => new(HttpStatusCode.BadRequest, "INVALID_REQUEST", message);
    public static PaymentException Unprocessable(string code, string message) => new(HttpStatusCode.UnprocessableEntity, code, message);
}
