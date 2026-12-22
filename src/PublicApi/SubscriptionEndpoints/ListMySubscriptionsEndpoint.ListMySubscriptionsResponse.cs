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

    /// <summary>
    /// The Maxio customer reference ("eshop:{username}") backing these
    /// subscriptions, or null when the shopper has never subscribed.
    /// </summary>
    public string? CustomerReference { get; set; }

    public string? CustomerEmail { get; set; }

    public List<UserSubscriptionDto> Subscriptions { get; set; } = new();
}