using System;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>A failure with a caller-safe message and the HTTP status to present.</summary>
public class PaymentException : Exception
{
    public int Status { get; }
    public string Code { get; }
    public PaymentException(int status, string code, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
        Code = code;
    }
}
