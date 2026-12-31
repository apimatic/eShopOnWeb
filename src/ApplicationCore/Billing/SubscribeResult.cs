namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum SubscribeOutcome
{
    Created,

    /// <summary>The user already had a live subscription to the plan.</summary>
    AlreadySubscribed,

    /// <summary>The provider has not confirmed the outcome; nothing may be reported as done or failed.</summary>
    Processing
}

/// <param name="Outcome">What happened.</param>
/// <param name="Subscription">Null only while the outcome is <see cref="SubscribeOutcome.Processing"/>.</param>
public record SubscribeResult(SubscribeOutcome Outcome, UserSubscription? Subscription);
