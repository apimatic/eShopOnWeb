namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum SubscribeOutcome
{
    /// <summary>This request created the subscription.</summary>
    Created,

    /// <summary>The shopper already had this plan; nothing was created.</summary>
    AlreadySubscribed,

    /// <summary>The provider may or may not have acted yet; the outcome is being settled in the background.</summary>
    Pending
}

/// <param name="Subscription">Null when <paramref name="Outcome"/> is <see cref="SubscribeOutcome.Pending"/>.</param>
public record SubscribeResult(SubscribeOutcome Outcome, SubscriptionPlan Plan, CustomerSubscription? Subscription);
