using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    [Required]
    public string ProductHandle { get; init; } = "";
}

public sealed class ListPlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

public sealed class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(SubscribeRequest request, Enrollment enrollment) : base(request.CorrelationId())
    {
        Subscription = enrollment.Subscription;
        Created = enrollment.Created;
    }

    public SubscriptionDetails Subscription { get; }
    public bool Created { get; }
}

public sealed class MySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionDetails> Subscriptions { get; init; }
}
