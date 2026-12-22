using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>A subscription plan (Maxio product) offered by the configured product family.</summary>
public class SubscriptionPlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? InitialChargeInCents { get; set; }
    public int? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public bool? RequireCreditCard { get; set; }
    public bool? Taxable { get; set; }
}

/// <summary>A customer's subscription as recorded in Maxio.</summary>
public class SubscriptionDto
{
    public int Id { get; set; }
    public string State { get; set; } = string.Empty;
    public int? ProductPriceInCents { get; set; }
    public int? CurrentBillingAmountInCents { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }

    /// <summary>
    /// The date the subscription next bills/renews. Advanced Billing reports this as
    /// next_assessment_at (falling back to current_period_ends_at when absent).
    /// </summary>
    public DateTimeOffset? NextBillingDate => NextAssessmentAt ?? CurrentPeriodEndsAt;

    public DateTimeOffset? TrialStartedAt { get; set; }
    public DateTimeOffset? TrialEndedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public SubscriptionPlanDto? Plan { get; set; }
    public string? CustomerEmail { get; set; }
    public int? CustomerId { get; set; }
}

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (the system of record).
/// This is an additive capability alongside the one-time Catalog → Basket → Order flow.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>Lists the subscription plans (Maxio products) in the configured product family.</summary>
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the given eShopOnWeb user (idempotent) and
    /// subscribes them to the plan with the given handle. If the user already has a
    /// live subscription to that plan, the existing subscription is returned instead of
    /// creating a duplicate (safe against double-clicks).
    /// </summary>
    Task<SubscriptionDto> SubscribeAsync(string userName, string productHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists all subscriptions recorded in Maxio for the given eShopOnWeb user.</summary>
    Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}