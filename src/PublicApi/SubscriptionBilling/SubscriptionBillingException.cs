using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

internal sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
