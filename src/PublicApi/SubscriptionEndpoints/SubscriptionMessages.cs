using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string ProductHandle { get; set; } = string.Empty;
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(SubscribeRequest request, ShopperSubscription subscription) : base(request.CorrelationId())
    {
        Subscription = subscription;
    }

    public ShopperSubscription Subscription { get; }
}

public class SubscriptionPlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<ShopperSubscription> Subscriptions { get; init; }
}
