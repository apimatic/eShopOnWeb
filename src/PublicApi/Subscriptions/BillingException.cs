using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Application-owned boundary error. SDK exception types and raw provider messages
/// never cross into an HTTP response; only the status and a caller-safe description do.
/// </summary>
public sealed class BillingException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public BillingException(int statusCode, string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
    }
}
