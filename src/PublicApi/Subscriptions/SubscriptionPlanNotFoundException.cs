using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>The requested plan handle is not in the configured Maxio product family.</summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No active subscription plan with handle '{planHandle}' was found in the configured product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}
