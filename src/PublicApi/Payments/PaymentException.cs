using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A payment failure already translated into something a caller can be told.</summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, string? debugId = null, bool outcomeUnknown = false, string? issue = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
        Issue = issue;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public string? DebugId { get; }
    public string? Issue { get; }

    /// <summary>True when the connection failed after PayPal may have acted.</summary>
    public bool OutcomeUnknown { get; }

    public static PaymentException NotFound(string what) => new(404, "not_found", $"{what} was not found.");
    public static PaymentException Conflict(string message, string code = "conflict") => new(409, code, message);
    public static PaymentException Invalid(string message) => new(400, "invalid_request", message);
}
