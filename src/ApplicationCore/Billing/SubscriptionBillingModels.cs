using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record BillingUser(string UserId, string UserName, string Email);

public sealed record SubscriptionPricePointModel(
    int Id,
    string? Name,
    string? Handle,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool IsDefault,
    string? Type,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? InitialChargeInCents);

public sealed record SubscriptionPlanModel(
    int Id,
    string? Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    int? DefaultPricePointId,
    string? ProductPricePointName,
    bool RequireCreditCard,
    bool Taxable,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? InitialChargeInCents,
    IReadOnlyList<SubscriptionPricePointModel> PricePoints);

public sealed record SubscriptionPurchaseRequest(
    string? PlanHandle,
    int? PlanId,
    string? PricePointHandle,
    int? PricePointId);

public sealed record SubscriptionSummary(
    int Id,
    int CustomerId,
    string? CustomerReference,
    int? ProductId,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    int? ProductPricePointId,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    string? Reference);

public sealed record SubscribeOutcome(SubscriptionSummary Subscription, bool Created);
