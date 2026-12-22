using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A subscription plan offered by the Maxio product family.</summary>
public record SubscriptionPlanDto(
    long Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    long? InitialChargeInCents,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequireCreditCard);

/// <summary>A subscription belonging to the authenticated shopper.</summary>
public record MySubscriptionDto(
    long Id,
    string State,
    string? ProductHandle,
    string? ProductName,
    long ProductPriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    string? PaymentCollectionMethod);

/// <summary>Result of a subscribe operation.</summary>
/// <param name="Subscription">The shopper's subscription after the operation.</param>
/// <param name="AlreadySubscribed">True when the subscription already existed and was returned as-is (idempotent re-subscribe).</param>
/// <param name="MaxioCustomerId">The Maxio customer id backing the eShopOnWeb user.</param>
public record SubscribeResultDto(
    MySubscriptionDto Subscription,
    bool AlreadySubscribed,
    long MaxioCustomerId);