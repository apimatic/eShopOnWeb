using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure that is safe to show to the caller (no SDK/internal details).</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public PaymentException(int statusCode, string message, Exception? inner = null) : base(message, inner)
        => StatusCode = statusCode;
}
