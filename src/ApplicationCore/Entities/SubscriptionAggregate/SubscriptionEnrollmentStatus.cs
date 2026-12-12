namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionEnrollmentStatus
{
    /// <summary>Claim taken; provider calls in flight.</summary>
    Pending = 0,

    /// <summary>The provider holds the subscription and its id is recorded.</summary>
    Active = 1,

    /// <summary>The create was sent but its outcome could not be read; settle by reference lookup.</summary>
    Unknown = 2,
}
