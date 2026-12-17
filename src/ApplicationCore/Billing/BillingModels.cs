using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionPlan(
    int Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? TrialPriceInCents,
    bool RequireCreditCard,
    bool Taxable,
    int ProductFamilyId,
    string ProductFamilyHandle,
    string ProductFamilyName,
    int? ProductPricePointId,
    string? ProductPricePointName);

public sealed record CustomerSubscription(
    int SubscriptionId,
    int CustomerId,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    string? Reference,
    string? PaymentCollectionMethod);

public sealed record MaxioCustomer(
    int Id,
    string? Reference,
    string? FirstName,
    string? LastName,
    string? Email);

public sealed record SubscribeResult(CustomerSubscription Subscription, bool Created);
