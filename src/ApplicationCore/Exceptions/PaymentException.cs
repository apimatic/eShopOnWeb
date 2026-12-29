using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>A payment failure with the HTTP status the caller should see and a caller-safe message.</summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string message, string? code = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string? Code { get; }
}
