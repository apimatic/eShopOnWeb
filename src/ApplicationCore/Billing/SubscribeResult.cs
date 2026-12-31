namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum SubscribeStatus
{
    /// <summary>This request created the subscription.</summary>
    Created,

    /// <summary>The shopper already had a live subscription to the plan; nothing was created.</summary>
    AlreadySubscribed,

    /// <summary>The subscription was requested but its outcome is not known yet.</summary>
    Pending
}

/// <param name="Subscription">Null only when <paramref name="Status"/> is <see cref="SubscribeStatus.Pending"/>.</param>
public record SubscribeResult(SubscribeStatus Status, CustomerSubscription? Subscription);
