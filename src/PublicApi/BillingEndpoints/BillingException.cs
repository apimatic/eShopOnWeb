using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// The billing request could not be carried out. <see cref="StatusCode"/> is the HTTP status the caller gets
/// (4xx when the caller can act on the reason, 5xx when the app or the billing provider failed).
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
