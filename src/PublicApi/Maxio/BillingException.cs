using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>An error the billing endpoints answer with a given HTTP status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}
