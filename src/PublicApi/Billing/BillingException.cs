using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the application cannot carry out; surfaces as an HTTP status with a reason.</summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string message, bool ambiguous = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Ambiguous = ambiguous;
    }

    public int StatusCode { get; }

    /// <summary>True when the write may still have reached Maxio (timeout, dropped connection, unreadable 2xx, 5xx).</summary>
    public bool Ambiguous { get; }
}
