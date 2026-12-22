using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's enrollment in a plan, as recorded by the billing system of record (Maxio).
/// Mirrors the subset of the Maxio Subscription schema the storefront needs.
/// </summary>
public record UserSubscription(
    int Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    int PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTime? NextBillingDate,
    DateTime? CreatedAt,
    DateTime? ActivatedAt,
    DateTime? ExpiresAt);