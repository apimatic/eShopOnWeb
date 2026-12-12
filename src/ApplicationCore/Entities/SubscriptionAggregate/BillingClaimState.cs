namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Lifecycle of a local claim that guards one write to the external billing system.
/// </summary>
public enum BillingClaimState
{
    /// <summary>The claim is held and the billing-system write is in flight.</summary>
    Pending = 0,

    /// <summary>The billing system confirmed the write; the external id is recorded.</summary>
    Completed = 1,

    /// <summary>
    /// The write may or may not have landed (transport failure / timeout). The next request for
    /// the same claim re-reads the billing system by reference before anything is re-sent.
    /// </summary>
    Unknown = 2
}
