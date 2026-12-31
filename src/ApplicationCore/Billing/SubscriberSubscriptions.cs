using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public record PendingSubscription(string PlanHandle, DateTimeOffset RequestedAt);

/// <param name="Subscriptions">Every subscription the provider holds for the shopper, ended ones included.</param>
/// <param name="Pending">Subscribe requests whose outcome is not confirmed yet.</param>
public record SubscriberSubscriptions(IReadOnlyList<PlanSubscription> Subscriptions, IReadOnlyList<PendingSubscription> Pending);
