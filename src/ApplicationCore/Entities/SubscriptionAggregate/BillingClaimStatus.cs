namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum BillingClaimStatus
{
    /// <summary>A request owns the claim and is talking to the billing system.</summary>
    Pending = 0,

    /// <summary>The billing write is confirmed and its result recorded.</summary>
    Completed = 1,

    /// <summary>
    /// The billing write may have landed but could not be confirmed. The next request for the same key takes the
    /// claim over and re-reads the billing system by reference before it writes anything.
    /// </summary>
    OutcomeUnknown = 2,
}
