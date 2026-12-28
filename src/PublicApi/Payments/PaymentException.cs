using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure in the payment flows, already shaped for the caller (status + safe message).</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public string? DebugId { get; }
    /// <summary>True when the provider may or may not have carried out the write.</summary>
    public bool OutcomeUnknown { get; }

    public PaymentException(int statusCode, string code, string message, string? debugId = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    public static PaymentException NotFound(string what) => new(404, "NOT_FOUND", $"{what} was not found.");
    public static PaymentException Conflict(string code, string message) => new(409, code, message);
    public static PaymentException Invalid(string message) => new(400, "INVALID_REQUEST", message);
}
