using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing operations. The billing provider is the system of record;
/// implementations must make customer and subscription creation idempotent for a given user.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    Task<SubscribeResult> SubscribeAsync(
        SubscriberIdentity subscriber,
        string? planHandle,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken = default);
}

public sealed record SubscribeResult(
    SubscriptionSummary Subscription,
    bool CustomerCreated,
    bool AlreadyExisted);

public sealed class SubscriptionPlanNotFoundException : System.Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No subscription plan with handle '{planHandle}' is available.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

public sealed class BillingConfigurationException : System.Exception
{
    public BillingConfigurationException(string message)
        : base(message)
    {
    }
}