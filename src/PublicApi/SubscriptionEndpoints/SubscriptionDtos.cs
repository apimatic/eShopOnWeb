using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public int ProductId { get; set; }

    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long PriceInCents { get; set; }

    public decimal Price => PriceInCents / 100m;

    public int Interval { get; set; }

    public string IntervalUnit { get; set; } = string.Empty;

    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    public int? PricePointId { get; set; }

    public string? PricePointHandle { get; set; }

    public string? PricePointName { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }

    public string? Reference { get; set; }

    public int CustomerId { get; set; }

    public string State { get; set; } = string.Empty;

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    public long PriceInCents { get; set; }

    public decimal Price => PriceInCents / 100m;

    public string? Currency { get; set; }

    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public string? PaymentCollectionMethod { get; set; }

    public int? PricePointId { get; set; }
}

public class SubscriptionOperationResult
{
    public SubscriptionOperationResult(SubscriptionDto subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public SubscriptionDto Subscription { get; }

    public bool Created { get; }
}
