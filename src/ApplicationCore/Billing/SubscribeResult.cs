namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum SubscribeOutcome
{
    /// <summary>A new subscription was created.</summary>
    Created,

    /// <summary>The shopper already had a live subscription to the plan; nothing new was created.</summary>
    AlreadySubscribed,

    /// <summary>The request was accepted but its result is not known yet. It is settled in the background.</summary>
    Processing
}

/// <param name="Subscription">The subscription; null only when <paramref name="Outcome"/> is <see cref="SubscribeOutcome.Processing"/>.</param>
public record SubscribeResult(SubscribeOutcome Outcome, CustomerSubscription? Subscription);
