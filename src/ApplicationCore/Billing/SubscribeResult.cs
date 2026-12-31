namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Subscription">Null only while <paramref name="Status"/> is <see cref="SubscribeStatus.Pending"/>.</param>
public record SubscribeResult(SubscribeStatus Status, SubscriptionPlan Plan, CustomerSubscription? Subscription);

public enum SubscribeStatus
{
    /// <summary>This request created the subscription.</summary>
    Created,
    /// <summary>The shopper already had the subscription; nothing was created.</summary>
    Existing,
    /// <summary>The provider has not confirmed the outcome yet. It is settled in the background.</summary>
    Pending
}
