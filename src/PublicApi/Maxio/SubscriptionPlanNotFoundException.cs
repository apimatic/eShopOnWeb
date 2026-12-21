using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thrown when a subscribe request names a plan handle that the configured Maxio product
/// family does not offer (the cross-operation invariant enforced before any claim or write).
/// </summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Plan handle '{planHandle}' is not one of the plans offered by the configured product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}