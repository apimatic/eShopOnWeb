using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when the external billing system rejects or fails to handle a
/// request. <see cref="UpstreamStatusCode"/> carries the HTTP status returned
/// by the billing system, which callers can use for idempotency handling
/// (e.g. 409 = duplicate submission already in flight).
/// </summary>
public class BillingApiException : Exception
{
    public BillingApiException(int upstreamStatusCode, string message) : base(message)
    {
        UpstreamStatusCode = upstreamStatusCode;
    }

    public int UpstreamStatusCode { get; }
}