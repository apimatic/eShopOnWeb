using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A caller-facing failure with the HTTP status the endpoint should answer with.
/// </summary>
public class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
