using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanDto
{
    public long ProductId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = "month";
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public bool HasTrial => TrialInterval is > 0;
    public long? SetupFeeInCents { get; set; }
    public bool RequiresPaymentMethod { get; set; }
    public string? ProductFamilyHandle { get; set; }
}

public sealed class SubscriptionDto
{
    public long SubscriptionId { get; set; }
    public string? Reference { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public string? PaymentCollectionMethod { get; set; }

    public bool IsActive =>
        string.Equals(State, "active", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(State, "trialing", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(State, "assessing", StringComparison.OrdinalIgnoreCase);
}

public sealed class SubscribeResult
{
    public SubscribeResult(SubscriptionDto subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public SubscriptionDto Subscription { get; }
    public bool Created { get; }
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No active plan with handle '{planHandle}' exists in the configured Maxio product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

public sealed class PlanRequiresPaymentMethodException : Exception
{
    public PlanRequiresPaymentMethodException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method. This integration does not collect payment details.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeResult> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken);
}