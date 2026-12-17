using System;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeSubscriptionResponse : BaseResponse
{
    public SubscribeSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscribeSubscriptionResponse()
    {
    }

    [JsonPropertyName("created")]
    public bool Created { get; set; }

    [JsonPropertyName("subscription")]
    public SubscriptionSummary Subscription { get; set; } = new();
}
