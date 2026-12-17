using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record BillingCustomerIdentity(
    string UserId,
    string Reference,
    string Email,
    string FirstName,
    string LastName);

public sealed record SubscriptionPlan(
    int Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit,
    int? DefaultPricePointId,
    string? DefaultPricePointHandle,
    bool RequireCreditCard,
    bool Taxable,
    string? ProductFamilyHandle,
    string? ProductFamilyName);

public sealed record SubscriptionDetails(
    int Id,
    string? Reference,
    string State,
    int? ProductId,
    string? PlanHandle,
    string? PlanName,
    string? PlanDescription,
    long PriceInCents,
    decimal Price,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    int? CustomerId,
    string? CustomerReference,
    string? PaymentCollectionMethod);


