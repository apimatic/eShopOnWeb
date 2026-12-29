using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure with a caller-safe message and the HTTP status the API should answer with.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public PaymentException(int statusCode, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}
