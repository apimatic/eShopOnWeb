using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The requested plan is not one this store offers.</summary>
public class UnknownSubscriptionPlanException : Exception
{
    public UnknownSubscriptionPlanException(string planHandle)
        : base($"Unknown subscription plan: {planHandle}.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}
