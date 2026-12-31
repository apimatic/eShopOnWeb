using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListMySubscriptionsResponse()
    {
    }

    /// <summary>All of the caller's subscriptions, newest first, ended ones included.</summary>
    public List<SubscriptionDto> Subscriptions { get; set; } = new List<SubscriptionDto>();

    /// <summary>Subscribe requests that are not confirmed yet.</summary>
    public List<PendingSubscriptionDto> PendingSubscriptions { get; set; } = new List<PendingSubscriptionDto>();
}
