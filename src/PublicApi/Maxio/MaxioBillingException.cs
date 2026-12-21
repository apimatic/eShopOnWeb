using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A billing-integration failure carrying a caller-safe message and the HTTP status to present.</summary>
public class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        IsAmbiguousWrite = false;
    }

    public int StatusCode { get; }

    /// <summary>True when the provider may have acted although we got no usable answer.</summary>
    public bool IsAmbiguousWrite { get; init; }
}
