using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>The eShopOnWeb user as the billing system should know them.</summary>
/// <param name="Reference">Stable, deterministic customer reference derived from the user's identity.</param>
public record BillingCustomer(string Reference, string Email, string FirstName, string LastName);

public record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents, int? Interval, string? IntervalUnit);

public record UserSubscription(
    long SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

/// <summary>Recurring-subscription billing (system of record: the billing provider).</summary>
public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>Idempotent: a repeat for a plan the user already holds returns the existing subscription.</summary>
    Task<UserSubscription> SubscribeAsync(BillingCustomer customer, string? planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<UserSubscription>> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken);

    Task<UserSubscription> SwitchPlanAsync(BillingCustomer customer, long subscriptionId, string newPlanHandle, CancellationToken cancellationToken);

    Task<UserSubscription> CancelAsync(BillingCustomer customer, long subscriptionId, CancellationToken cancellationToken);
}
