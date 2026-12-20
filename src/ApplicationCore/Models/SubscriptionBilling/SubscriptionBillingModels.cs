using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models.SubscriptionBilling;

/// <summary>
/// A purchasable recurring plan from the configured Maxio product family.
/// </summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// The eShopOnWeb identity that owns a Maxio customer. The reference is stable
/// across restarts and is the key used to avoid creating duplicate customers.
/// </summary>
public sealed record SubscriptionOwner(
    string Reference,
    string Email,
    string FirstName,
    string LastName);

/// <summary>
/// A request to enroll an owner in one of the configured plans.
/// </summary>
public sealed record SubscribeRequest(SubscriptionOwner Owner, string PlanHandle);

/// <summary>
/// The billing state of a subscription, as reported by Maxio.
/// </summary>
public sealed record SubscriptionDetails(
    long Id,
    string Reference,
    long CustomerId,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string State,
    DateTimeOffset? NextBillingDate,
    string PaymentCollectionMethod);
