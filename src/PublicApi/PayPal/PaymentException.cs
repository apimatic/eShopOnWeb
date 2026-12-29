using System;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>A failure already translated into something safe to show a caller.</summary>
public sealed class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, string? debugId = null,
        bool outcomeUnknown = false, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public string? DebugId { get; }

    /// <summary>The write may or may not have reached PayPal (connection dropped / timeout / unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public static PaymentException NotFound(string what) => new(404, "not_found", $"{what} was not found.");
    public static PaymentException Conflict(string code, string message) => new(409, code, message);
    public static PaymentException Invalid(string message) => new(400, "invalid_request", message);
    public static PaymentException Unprocessable(string code, string message) => new(422, code, message);
}
