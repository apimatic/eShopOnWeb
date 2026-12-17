using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(
        string message,
        int statusCode,
        SubscriptionBillingFailureKind kind,
        int? providerStatusCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
    }

    public int StatusCode { get; }
    public SubscriptionBillingFailureKind Kind { get; }
    public int? ProviderStatusCode { get; }
}
