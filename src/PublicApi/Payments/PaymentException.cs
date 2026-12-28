using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// A payment failure already translated to what the caller may see: an HTTP status and a
/// caller-safe message. <see cref="UnknownOutcome"/> means the provider may have acted anyway.
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string message, bool unknownOutcome = false, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        UnknownOutcome = unknownOutcome;
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public bool UnknownOutcome { get; }
    public string? DebugId { get; }

    public static PaymentException NotFound(string what) => new(404, $"{what} was not found.");
    public static PaymentException Conflict(string message) => new(409, message);
    public static PaymentException BadRequest(string message) => new(400, message);
}
