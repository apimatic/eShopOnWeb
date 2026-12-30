using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb shopper a billing operation acts for. <see cref="Reference"/> is the stable key that ties the
/// shopper to exactly one customer record in the billing system; it must never change for a given shopper.
/// </summary>
public sealed record BillingCustomer(string Reference, string Email, string UserName);

/// <summary>A plan (recurring product) the shopper can subscribe to.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans offered by the configured product family. <see cref="IsTruncated"/> is true when paging stopped
/// before the billing system signalled the end of the list, so <see cref="Plans"/> may be incomplete.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

/// <summary>A subscription held by the shopper, as the billing system of record reports it.</summary>
public sealed record CustomerSubscription(
    int Id,
    string State,
    bool IsActive,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt,
    string? PendingPlanHandle,
    string? PaymentCollectionMethod);

/// <summary>How a write was settled.</summary>
public enum BillingWriteOutcome
{
    /// <summary>The write was sent and the billing system carried it out.</summary>
    Performed,

    /// <summary>The record was already in the requested state (a repeat, e.g. a double-click); nothing was sent.</summary>
    AlreadyInEffect,

    /// <summary>The connection failed after sending; a follow-up read proved the write took effect.</summary>
    ConfirmedAfterUnknownOutcome,
}

public sealed record SubscriptionWriteResult(CustomerSubscription Subscription, BillingWriteOutcome Outcome);
