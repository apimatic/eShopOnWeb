using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum SubscribeStatus
{
    /// <summary>A new subscription was created by this request.</summary>
    Created,

    /// <summary>The shopper already holds a subscription to the requested plan (e.g. a double-click).</summary>
    AlreadySubscribed,

    /// <summary>
    /// The provider may or may not have created the subscription (the connection failed after sending).
    /// It is recorded locally and settled by reference on the shopper's next request.
    /// </summary>
    Pending,
}

public sealed record SubscribeResult(SubscribeStatus Status, BillingSubscription? Subscription);

public sealed record MySubscriptionsResult(IReadOnlyList<BillingSubscription> Subscriptions, bool HasPendingSubscription);

/// <summary>The authenticated shopper, as identified by the caller's token.</summary>
public sealed record Subscriber(string UserName, string? Email);
