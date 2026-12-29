using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId, SubscriptionDto subscription) : base(correlationId)
    {
        Subscription = subscription;
    }

    public SubscriptionDto Subscription { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId, IReadOnlyList<SubscriptionPlanDto> plans, bool truncated) : base(correlationId)
    {
        Plans = plans;
        Truncated = truncated;
    }

    public IReadOnlyList<SubscriptionPlanDto> Plans { get; set; }

    /// <summary>True when the walk stopped at its page cap and more plans may exist.</summary>
    public bool Truncated { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId, IReadOnlyList<SubscriptionDto> subscriptions, bool truncated) : base(correlationId)
    {
        Subscriptions = subscriptions;
        Truncated = truncated;
    }

    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; }

    /// <summary>True when the walk stopped at its page cap and more subscriptions may exist.</summary>
    public bool Truncated { get; set; }
}
