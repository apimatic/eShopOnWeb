using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string? PayPalDebugId { get; }

    public PaymentException(int statusCode, string message, string? paypalDebugId = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        PayPalDebugId = paypalDebugId;
    }
}
