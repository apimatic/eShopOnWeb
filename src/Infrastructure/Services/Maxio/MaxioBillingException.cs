using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// A subscription-domain failure that can be mapped to an HTTP status by the API host.
/// </summary>
public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
