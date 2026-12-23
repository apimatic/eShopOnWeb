using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingFailure(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
