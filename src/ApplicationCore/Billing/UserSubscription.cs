using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public record UserSubscription(
    int? Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    bool IsLive,
    DateTimeOffset? NextBillingAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt);

/// <param name="Subscriptions">Every subscription the billing provider holds for the user, in any state.</param>
/// <param name="PendingPlanHandles">Plans whose subscribe request has no confirmed outcome yet.</param>
public record UserSubscriptionList(
    IReadOnlyList<UserSubscription> Subscriptions,
    IReadOnlyList<string> PendingPlanHandles);
