using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A payment operation failed in a way the caller should hear about. <see cref="StatusCode"/> is the
/// HTTP status to answer with; <see cref="DebugId"/> is PayPal's correlation id when there is one.
/// </summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }
    public string? DebugId { get; }

    public PaymentException(int statusCode, string message, string? code = null, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
    }
}
