using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>A payment operation could not be completed. <see cref="StatusCode"/> is the HTTP status to present.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    /// <summary>Provider correlation id (PayPal debug id), safe to hand to support.</summary>
    public string? CorrelationId { get; }

    public PaymentException(int statusCode, string message, string? correlationId = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        CorrelationId = correlationId;
    }

    public static PaymentException NotFound(string message) => new(404, message);
    public static PaymentException Conflict(string message) => new(409, message);
    public static PaymentException Invalid(string message) => new(400, message);
}
