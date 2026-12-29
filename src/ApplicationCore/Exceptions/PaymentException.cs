using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>A payment failure with a caller-safe message and the HTTP status it should surface as.</summary>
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
