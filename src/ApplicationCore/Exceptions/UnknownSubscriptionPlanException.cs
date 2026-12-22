using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when a subscription is requested for a plan handle that does not exist
/// (or is not part of the configured Maxio product family).
/// </summary>
public class UnknownSubscriptionPlanException : Exception
{
    public string PlanHandle { get; }

    public UnknownSubscriptionPlanException(string planHandle)
        : base($"No subscription plan found with handle '{planHandle}'.")
    {
        PlanHandle = planHandle;
    }
}