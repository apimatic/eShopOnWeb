using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public long Id { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public bool RequireCreditCard { get; init; }
    public bool Archived { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public long? TrialPriceInCents { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? ProductFamilyId { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? ProductFamilyName { get; init; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            RequireCreditCard = plan.RequireCreditCard,
            Archived = plan.Archived,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            TrialPriceInCents = plan.TrialPriceInCents,
            InitialChargeInCents = plan.InitialChargeInCents,
            ProductFamilyId = plan.ProductFamilyId,
            ProductFamilyHandle = plan.ProductFamilyHandle,
            ProductFamilyName = plan.ProductFamilyName
        };
    }
}

public class SubscriptionDto
{
    public long Id { get; init; }
    public long SubscriptionId { get; init; }
    public long CustomerId { get; init; }
    public string? Reference { get; init; }
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public decimal Price { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public SubscriptionPlanDto? Plan { get; init; }

    public static SubscriptionDto From(BillingSubscription subscription)
    {
        var plan = subscription.Plan ?? new SubscriptionPlan
        {
            Id = subscription.ProductId,
            Handle = subscription.ProductHandle ?? string.Empty,
            Name = subscription.ProductName ?? string.Empty,
            PriceInCents = subscription.PriceInCents,
            Interval = subscription.Interval ?? 0,
            IntervalUnit = subscription.IntervalUnit ?? string.Empty
        };

        return new SubscriptionDto
        {
            Id = subscription.Id,
            SubscriptionId = subscription.Id,
            CustomerId = subscription.CustomerId,
            Reference = subscription.Reference,
            PlanHandle = plan.Handle,
            PlanName = plan.Name,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.PriceInCents / 100m,
            Interval = subscription.Interval ?? plan.Interval,
            IntervalUnit = subscription.IntervalUnit ?? plan.IntervalUnit,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            UpdatedAt = subscription.UpdatedAt,
            Plan = SubscriptionPlanDto.From(plan)
        };
    }
}
