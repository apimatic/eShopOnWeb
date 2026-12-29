using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// A failure of a payment operation, already translated to a caller-safe status and message.
/// Never carries card data or SDK/exception text.
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, string? debugId = null,
        IReadOnlyList<string>? issues = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public string Code { get; }
    /// <summary>PayPal correlation id, when the provider returned one.</summary>
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
    /// <summary>True when the provider may have acted although the call did not complete.</summary>
    public bool OutcomeUnknown { get; }

    public static PaymentException NotFound(string what) => new(404, "not_found", $"{what} was not found.");
    public static PaymentException Conflict(string code, string message) => new(409, code, message);
    public static PaymentException Invalid(string message) => new(400, "invalid_request", message);
}
