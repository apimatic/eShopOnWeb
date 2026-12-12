namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum EnrollmentStatus
{
    /// <summary>Claimed locally; the subscription create has not completed yet.</summary>
    Pending = 0,

    /// <summary>The billing provider confirmed the subscription.</summary>
    Active = 1,

    /// <summary>
    /// The create may or may not have landed at the billing provider (connection lost, timeout,
    /// unreadable response) and the follow-up lookup could not settle it yet.
    /// </summary>
    Unknown = 2,
}
