namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum SubscribeOutcome
{
    Created,

    /// <summary>The shopper already had a live subscription to the plan; nothing was created.</summary>
    AlreadySubscribed,

    /// <summary>The request was sent but is not confirmed yet. It is settled when subscriptions are next read.</summary>
    PendingConfirmation
}

/// <param name="Outcome">What happened.</param>
/// <param name="Plan">The plan that was asked for.</param>
/// <param name="Subscription">The subscription; null only when confirmation is pending.</param>
public record SubscribeResult(SubscribeOutcome Outcome, SubscriptionPlan Plan, PlanSubscription? Subscription);
