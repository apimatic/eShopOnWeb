using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string handle)
        : base($"No subscribable plan with handle '{handle}' was found in the configured product family.")
    {
    }
}

public sealed class SubscriptionPlanUnavailableException : Exception
{
    public SubscriptionPlanUnavailableException(string handle, string reason)
        : base($"Plan '{handle}' is not available for subscription: {reason}")
    {
    }
}
