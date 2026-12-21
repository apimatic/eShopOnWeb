using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>
/// The eShopOnWeb identity needed to map a shopper to a Maxio customer.
/// No Maxio identifier is supplied by the caller - all Maxio references are derived from <see cref="UserId"/>.
/// </summary>
public sealed record SubscriptionCustomer(string UserId, string Email, string FirstName, string LastName);

/// <summary>
/// A purchasable plan, read from the configured Maxio product family.
/// </summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    int PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// The user-facing view of a Maxio subscription. Maxio remains the system of record.
/// </summary>
public sealed record UserSubscription(
    long Id,
    string PlanHandle,
    string? PlanName,
    decimal Price,
    int PriceInCents,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentDate,
    DateTimeOffset? ActivatedAt,
    long CustomerId,
    string? Reference,
    string? PaymentCollectionMethod);

/// <summary>
/// Result of a subscribe request. <see cref="Created"/> is false when an existing
/// subscription was returned (for example, when a request is retried).
/// </summary>
public sealed record SubscriptionResult(UserSubscription Subscription, bool Created);
