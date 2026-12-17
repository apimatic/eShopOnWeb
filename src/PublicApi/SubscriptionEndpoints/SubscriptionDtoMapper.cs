using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionDtoMapper
{
    public static SubscriptionPlanDto ToDto(SubscriptionPlan plan)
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
            TrialPriceInCents = plan.TrialPriceInCents,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            ExpirationInterval = plan.ExpirationInterval,
            ExpirationIntervalUnit = plan.ExpirationIntervalUnit,
            ProductFamilyId = plan.ProductFamilyId,
            ProductFamilyHandle = plan.ProductFamilyHandle,
            ProductFamilyName = plan.ProductFamilyName,
            ArchivedAt = plan.ArchivedAt
        };
    }

    public static SubscriptionDto ToDto(SubscriptionDetails subscription)
    {
        var plan = new SubscriptionPlanDto
        {
            Handle = subscription.ProductHandle,
            Name = subscription.ProductName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit
        };

        return new SubscriptionDto
        {
            Id = subscription.Id,
            SubscriptionId = subscription.SubscriptionId,
            CustomerId = subscription.CustomerId,
            Reference = subscription.Reference,
            State = subscription.State,
            ProductHandle = subscription.ProductHandle,
            PlanHandle = subscription.ProductHandle,
            ProductName = subscription.ProductName,
            PlanName = subscription.ProductName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Currency = subscription.Currency,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            NextBillingDate = subscription.NextBillingDate,
            NextBillingAt = subscription.NextBillingAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            UpdatedAt = subscription.UpdatedAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            Plan = plan
        };
    }
}
