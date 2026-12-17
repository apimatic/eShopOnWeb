using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse()
    {
    }

    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId)
    {
    }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    public static SubscriptionPlanDto MapPlan(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            ProductHandle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            TrialPriceInCents = plan.TrialPriceInCents,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            InitialChargeInCents = plan.InitialChargeInCents,
            ExpirationInterval = plan.ExpirationInterval,
            ExpirationIntervalUnit = plan.ExpirationIntervalUnit,
            RequestCreditCard = plan.RequestCreditCard,
            RequireCreditCard = plan.RequireCreditCard,
            Taxable = plan.Taxable,
            ProductPricePointId = plan.ProductPricePointId,
            ProductPricePointName = plan.ProductPricePointName,
            ProductPricePointHandle = plan.ProductPricePointHandle,
            ProductFamilyHandle = plan.ProductFamilyHandle
        };
    }
}
