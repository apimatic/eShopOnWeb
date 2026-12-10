using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out; <see cref="StatusCode"/> is the HTTP answer.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may have reached Maxio although we got no usable answer.</summary>
    public bool Ambiguous { get; }

    public BillingException(int statusCode, string message, bool ambiguous = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Ambiguous = ambiguous;
    }
}
