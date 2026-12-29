using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure with a caller-safe message and the HTTP status the API answers with.</summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string message, string? code = null, Exception? inner = null, bool outcomeUnknown = false, int? payPalStatus = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code ?? "payment_error";
        OutcomeUnknown = outcomeUnknown;
        PayPalStatus = payPalStatus;
    }

    public int StatusCode { get; }
    public string Code { get; }
    /// <summary>The write may have been carried out by PayPal (connection died / unreadable success body).</summary>
    public bool OutcomeUnknown { get; }
    public int? PayPalStatus { get; }

    public static PaymentException NotFound(string what) => new(404, $"{what} was not found.", "not_found");
    public static PaymentException Conflict(string message, string code = "conflict") => new(409, message, code);
    public static PaymentException BadRequest(string message) => new(400, message, "invalid_request");
}
