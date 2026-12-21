using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    /// <summary>Handle of the Maxio product family the plans belong to.</summary>
    public string? FamilyHandle { get; set; }

    /// <summary>Name of the Maxio product family the plans belong to.</summary>
    public string? FamilyName { get; set; }

    public List<SubscriptionPlanDto> SubscriptionPlans { get; set; } = new List<SubscriptionPlanDto>();
}