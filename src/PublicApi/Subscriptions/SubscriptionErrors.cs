using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class PlanNotFoundException : Exception
{
    public PlanNotFoundException(string planHandle)
        : base($"The subscription plan '{planHandle}' is not available in the configured catalog.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

public sealed class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }

    public SubscriptionConflictException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
