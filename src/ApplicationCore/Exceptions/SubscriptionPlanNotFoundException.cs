using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionPlanNotFoundException : Exception
{
    public string PlanHandle { get; }

    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No available subscription plan with handle '{planHandle}' was found.")
    {
        PlanHandle = planHandle;
    }
}
