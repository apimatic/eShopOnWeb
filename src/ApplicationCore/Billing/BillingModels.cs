using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring subscription plan (a Maxio product inside the configured product family),
/// described in billing-system-neutral terms.
/// </summary>
public sealed record BillingPlanInfo(
    long Id,
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    int Interval,
    string IntervalUnit,
    string? ProductFamilyHandle);

/// <summary>
/// A customer as known to the billing system.
/// </summary>
public sealed record BillingCustomerInfo(
    long Id,
    string? Reference,
    string Email,
    string? FirstName,
    string? LastName,
    string? Organization);

/// <summary>
/// The details used to look up an existing billing customer by reference,
/// or to create one when it does not exist yet.
/// </summary>
public sealed record BillingCustomerSeed(
    string Reference,
    string Email,
    string? FirstName,
    string? LastName,
    string? Organization);

/// <summary>
/// A request to enroll a customer on a plan. <see cref="SubscriptionReference"/> is an
/// application-generated unique key used to make subscription creation idempotent.
/// </summary>
public sealed record BillingSubscriptionRequest(
    string CustomerReference,
    string PlanHandle,
    string SubscriptionReference);

/// <summary>
/// A subscription as known to the billing system.
/// </summary>
public sealed record BillingSubscriptionInfo(
    long Id,
    string? State,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    int? PlanPriceInCents,
    int? PlanInterval,
    string? PlanIntervalUnit,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod);