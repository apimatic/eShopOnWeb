using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Raised when a plan handle does not match any product in the configured Maxio product family.
/// </summary>
public class MaxioPlanNotFoundException : Exception
{
    public MaxioPlanNotFoundException(string planHandle)
        : base($"No subscription plan with handle '{planHandle}' exists in the configured product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}