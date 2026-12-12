namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionEnrollmentState
{
    /// <summary>The claim row was taken; nothing has been written to the provider yet.</summary>
    Claimed = 0,

    /// <summary>The provider customer exists and is linked.</summary>
    CustomerLinked = 1,

    /// <summary>The subscription create is being sent to the provider.</summary>
    SubscriptionRequested = 2,

    /// <summary>The provider confirmed the subscription.</summary>
    Active = 3,

    /// <summary>The subscription create may have landed; settle by re-reading the provider by reference.</summary>
    OutcomeUnknown = 4,
}
