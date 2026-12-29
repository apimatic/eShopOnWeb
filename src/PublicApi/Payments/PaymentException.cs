using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// A payment failure that already carries the HTTP status and a caller-safe body. Raised by the gateway (PayPal
/// failures) and the payment service (state / ownership violations).
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, string? debugId = null,
        IReadOnlyList<string>? issues = null, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public int StatusCode { get; }
    public string Code { get; }
    /// <summary>PayPal's correlation id, when PayPal answered.</summary>
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public static PaymentException NotFound(string what) => new(404, "not_found", $"{what} was not found.");
    public static PaymentException Conflict(string code, string message) => new(409, code, message);
}
