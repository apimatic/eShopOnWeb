using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPricePointDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool IsDefault { get; set; }
    public string? Type { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public long? InitialChargeInCents { get; set; }
}

public class SubscriptionPlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? DefaultPricePointId { get; set; }
    public string? ProductPricePointName { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool Taxable { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public long? InitialChargeInCents { get; set; }
    public List<SubscriptionPricePointDto> PricePoints { get; set; } = new();
}

public class SubscriptionDetailsDto
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public string? CustomerReference { get; set; }
    public int? ProductId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? ProductPricePointId { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? Reference { get; set; }
}

public static class SubscriptionDtoMapper
{
    public static SubscriptionPlanDto Map(SubscriptionPlanModel plan)
    {
        var dto = new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.PriceInCents / 100m,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            DefaultPricePointId = plan.DefaultPricePointId,
            ProductPricePointName = plan.ProductPricePointName,
            RequireCreditCard = plan.RequireCreditCard,
            Taxable = plan.Taxable,
            TrialPriceInCents = plan.TrialPriceInCents,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            InitialChargeInCents = plan.InitialChargeInCents
        };

        foreach (var pricePoint in plan.PricePoints)
        {
            dto.PricePoints.Add(new SubscriptionPricePointDto
            {
                Id = pricePoint.Id,
                Name = pricePoint.Name,
                Handle = pricePoint.Handle,
                PriceInCents = pricePoint.PriceInCents,
                Price = pricePoint.PriceInCents / 100m,
                Interval = pricePoint.Interval,
                IntervalUnit = pricePoint.IntervalUnit,
                IsDefault = pricePoint.IsDefault,
                Type = pricePoint.Type,
                TrialPriceInCents = pricePoint.TrialPriceInCents,
                TrialInterval = pricePoint.TrialInterval,
                TrialIntervalUnit = pricePoint.TrialIntervalUnit,
                InitialChargeInCents = pricePoint.InitialChargeInCents
            });
        }

        return dto;
    }

    public static SubscriptionDetailsDto Map(SubscriptionSummary subscription)
    {
        return new SubscriptionDetailsDto
        {
            Id = subscription.Id,
            CustomerId = subscription.CustomerId,
            CustomerReference = subscription.CustomerReference,
            ProductId = subscription.ProductId,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.PriceInCents / 100m,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            ProductPricePointId = subscription.ProductPricePointId,
            State = subscription.State,
            NextBillingAt = subscription.NextBillingAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            UpdatedAt = subscription.UpdatedAt,
            Reference = subscription.Reference
        };
    }
}
