using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The caller, as known to the billing integration.</summary>
/// <param name="Reference">Stable per-user reference; sent to Maxio as the customer <c>reference</c>.</param>
/// <param name="Email">The user's e-mail address.</param>
public sealed record BillingUser(string Reference, string Email);

/// <summary>A plan (Maxio product) offered by the configured product family.</summary>
public sealed record BillingPlan(
    int? ProductId,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plans offered, and whether the list is known to be complete.</summary>
/// <param name="IsComplete">False when the page cap was hit before the provider signalled the end of the list.</param>
public sealed record PlanCatalog(IReadOnlyList<BillingPlan> Plans, bool IsComplete);

/// <summary>
/// How a subscription created without a payment method is collected. Which one a site accepts depends
/// on its invoicing architecture (Relationship Invoicing → remittance; statement-based → invoice).
/// </summary>
public enum BillingCollectionMethod
{
    Remittance,
    Invoice,
}

/// <summary>A subscription as held by Maxio (the billing system of record).</summary>
public sealed record BillingSubscription(
    int Id,
    string? Reference,
    string? State,
    bool IsTerminal,
    int? CustomerId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? PaymentCollectionMethod,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt);
