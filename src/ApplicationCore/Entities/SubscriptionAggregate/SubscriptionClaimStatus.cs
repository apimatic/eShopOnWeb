namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Lifecycle state of a subscription claim.
/// </summary>
public enum SubscriptionClaimStatus
{
    /// <summary>A subscribe request owns the claim and is calling the billing provider.</summary>
    InFlight = 0,

    /// <summary>The subscribe request settled: the subscription exists at the provider.</summary>
    Succeeded = 1,

    /// <summary>The subscribe request's outcome is unknown (the provider may or may not have acted); the next attempt settles it.</summary>
    Unknown = 2
}