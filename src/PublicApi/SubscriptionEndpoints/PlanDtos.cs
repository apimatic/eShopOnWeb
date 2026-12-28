using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public IReadOnlyList<PlanDto> Plans { get; set; } = new List<PlanDto>();

    /// <summary>True when the plan list was cut short by a page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId, SubscriptionDto subscription) : base(correlationId)
    {
        Subscription = subscription;
    }

    public SubscriptionResponse() { }

    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = new List<SubscriptionDto>();

    /// <summary>True when the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

/// <summary>Body of POST /api/subscriptions and POST /api/subscriptions/{id}/switch.</summary>
public class PlanHandleBody
{
    public string? PlanHandle { get; set; }
}
