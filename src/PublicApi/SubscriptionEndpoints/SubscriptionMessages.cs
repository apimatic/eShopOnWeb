using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required]
    public string PlanHandle { get; set; } = "";
}

public class ListSubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public class SubscribeResponse(SubscribeRequest request, Subscription subscription) : BaseResponse(request.CorrelationId())
{
    public Subscription Subscription { get; } = subscription;
}

public class MySubscriptionsResponse(IReadOnlyList<Subscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<Subscription> Subscriptions { get; } = subscriptions;
}
