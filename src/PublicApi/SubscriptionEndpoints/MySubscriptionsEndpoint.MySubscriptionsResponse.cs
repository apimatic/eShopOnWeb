using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsResponse()
    {
    }

    /// <summary>The caller's subscriptions as held by Maxio (the billing system of record), newest first.</summary>
    public List<SubscriptionDto> Subscriptions { get; set; } = new();

    /// <summary>Subscribe requests still being processed or awaiting confirmation from Maxio.</summary>
    public List<PendingSubscriptionDto> PendingSubscriptions { get; set; } = new();
}

public class PendingSubscriptionDto
{
    public string PlanHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    /// <summary><c>processing</c> or <c>awaiting_confirmation</c>.</summary>
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset RequestedAt { get; set; }
}
