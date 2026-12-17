using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit,
    string? PricePointHandle);

public sealed record SubscriptionInfo(
    long Id,
    string? Reference,
    string State,
    string PlanHandle,
    string? PlanName,
    long PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    long? CustomerId,
    string? PaymentCollectionMethod);

public sealed record BillingCustomer(
    string Reference,
    string Email,
    string FirstName,
    string LastName);
