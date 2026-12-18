using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionPlan(
    int Id,
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    int Interval,
    string IntervalUnit,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequireCreditCard,
    bool Taxable);

public sealed record SubscriptionSummary(
    int Id,
    string? Reference,
    string State,
    int? ProductId,
    string? PlanHandle,
    string? PlanName,
    int PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    int? CustomerId,
    string? CustomerReference,
    string? PaymentCollectionMethod,
    int? BalanceInCents);

public sealed record BillingSubscriber(
    string Reference,
    string Email,
    string FirstName,
    string LastName);

public sealed record SubscriptionCreationResult(
    SubscriptionSummary Subscription,
    bool Created);

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionCreationResult> SubscribeAsync(
        BillingSubscriber subscriber,
        string planHandle,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(
        string customerReference,
        CancellationToken cancellationToken = default);
}

public sealed class BillingPlanNotFoundException : Exception
{
    public BillingPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found in the configured Maxio product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

public sealed class BillingConfigurationException : Exception
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}
