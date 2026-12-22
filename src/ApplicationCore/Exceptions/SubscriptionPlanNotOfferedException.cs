using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The requested plan handle is not one of the plans the configured product family offers
/// (the cross-operation invariant: the subscribe write only accepts a handle the family-scoped
/// plan listing returned). Mapped to 400 at the API boundary.
/// </summary>
public class SubscriptionPlanNotOfferedException : Exception
{
    public string PlanHandle { get; }

    public SubscriptionPlanNotOfferedException(string planHandle)
        : base($"The plan '{planHandle}' is not among the subscription plans offered by this store.")
    {
        PlanHandle = planHandle;
    }
}