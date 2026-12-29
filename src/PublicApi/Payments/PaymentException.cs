using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The single failure type the payment code throws. Carries a caller-safe message and the HTTP status the
/// caller should see; <see cref="DebugId"/> is PayPal's correlation id when there is one.
/// </summary>
public sealed class PaymentException : Exception
{
    public int StatusCode { get; }
    public string? DebugId { get; }
    /// <summary>True when a write may or may not have reached PayPal (timeout / dropped connection / unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public PaymentException(int statusCode, string message, string? debugId = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    public static PaymentException NotFound(string what) => new(404, $"{what} not found.");
    public static PaymentException Conflict(string message) => new(409, message);
    public static PaymentException Invalid(string message) => new(422, message);
}
