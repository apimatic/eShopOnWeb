using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out a billing request. Carries the HTTP status and a caller-safe reason.
/// </summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    /// <summary>True when the write may have reached Maxio although no usable answer came back.</summary>
    public bool Unknown { get; init; }
}
