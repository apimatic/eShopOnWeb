using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An error the API answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    /// <summary>True when a write may have been carried out although we did not get an answer.</summary>
    public bool Ambiguous { get; }

    public BillingException(int statusCode, string message, Exception? inner = null, bool ambiguous = false) : base(message, inner)
    {
        StatusCode = statusCode;
        Ambiguous = ambiguous;
    }
}
