using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; set; } = string.Empty;
}

public sealed class SubscribeResponse : BaseResponse
{
    public SubscribeResponse()
    {
    }

    public SubscribeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public required Subscription Subscription { get; init; }
}

public sealed class ListPlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

public sealed class ListSubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<Subscription> Subscriptions { get; init; }
}
