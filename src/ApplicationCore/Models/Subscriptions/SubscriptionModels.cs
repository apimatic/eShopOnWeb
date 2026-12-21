using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

/// <summary>Identity of the caller, resolved from the JWT and the Identity store.</summary>
public sealed record SubscriptionIdentity(
    string UserReference,
    string Email,
    string FirstName,
    string LastName);

/// <summary>A subscribable plan read from the configured Maxio product family.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string Description,
    decimal Price,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>Subscription state as reported by Maxio.</summary>
public sealed record SubscriptionDetails(
    long MaxioSubscriptionId,
    long MaxioCustomerId,
    string SubscriptionReference,
    string PlanHandle,
    string PlanName,
    decimal Price,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt);

public sealed record SubscriptionResult(SubscriptionDetails Subscription, bool Created);
