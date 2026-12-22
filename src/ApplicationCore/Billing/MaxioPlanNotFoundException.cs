using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Thrown when a requested subscription plan (Maxio product) does not exist in the
/// configured Maxio product family, or is archived.
/// </summary>
public class MaxioPlanNotFoundException : Exception
{
    public string PlanHandle { get; }

    public MaxioPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found in the configured Maxio product family.")
    {
        PlanHandle = planHandle;
    }
}