using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>A payment operation failed in a way the caller can be told about (carries the HTTP status to use).</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }

    public PaymentException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static PaymentException NotFound(string message) => new(404, message);
    public static PaymentException BadRequest(string message) => new(400, message);
    public static PaymentException Conflict(string message) => new(409, message);
    /// <summary>PayPal refused the operation for a reason the caller or operator can act on.</summary>
    public static PaymentException Rejected(string message, Exception? inner = null) => new(422, message, inner);
    /// <summary>PayPal unreachable / outcome unknown / our credentials failed.</summary>
    public static PaymentException Upstream(string message, Exception? inner = null) => new(502, message, inner);
}
