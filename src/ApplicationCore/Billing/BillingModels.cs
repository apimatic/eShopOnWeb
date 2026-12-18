using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class SubscriptionPlanDto
{
    public long ProductId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public string Price { get; set; } = string.Empty;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public bool RequireCreditCard { get; set; }
    public string? DefaultPricePointHandle { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public long? TrialPriceInCents { get; set; }
}

public class BillingSubscriptionDto
{
    public long SubscriptionId { get; set; }
    public long CustomerId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public string? PlanDescription { get; set; }
    public long PriceInCents { get; set; }
    public string Price { get; set; } = string.Empty;
    public string? Currency { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public string? Reference { get; set; }
}

public class SubscribeCommand
{
    public string? ProductHandle { get; set; }
    public string? PlanHandle { get; set; }
    public string? PricePointHandle { get; set; }
}

public class SubscribeResult
{
    public BillingSubscriptionDto Subscription { get; set; } = new();
    public bool AlreadySubscribed { get; set; }
}

public interface IMaxioBillingService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscribeResult> SubscribeAsync(string username, SubscribeCommand command, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BillingSubscriptionDto>> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken = default);
}
