using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A failure that maps to an HTTP status and a caller-facing reason.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
