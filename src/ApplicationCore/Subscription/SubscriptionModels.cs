using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscription;

public sealed class SubscriptionPlan
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public bool RequiresPaymentMethod { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
}

public sealed class UserSubscription
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public string? Reference { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public bool IsActive { get; set; }
}

public sealed class SubscriptionEnrollmentResult
{
    public SubscriptionEnrollmentResult(UserSubscription subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public UserSubscription Subscription { get; }
    public bool Created { get; }
}

public interface IMaxioSubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionEnrollmentResult> SubscribeAsync(string userIdentifier, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserSubscription>> GetUserSubscriptionsAsync(string userIdentifier, CancellationToken cancellationToken = default);
}
