using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// A billing failure that has already been translated for the caller: <see cref="Exception.Message"/> is
/// safe to return, and <see cref="StatusCode"/> is the HTTP status to return it with.
/// </summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
