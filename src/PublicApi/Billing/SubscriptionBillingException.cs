using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class SubscriptionBillingException : Exception
{
    public int StatusCode { get; }

    public SubscriptionBillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}
