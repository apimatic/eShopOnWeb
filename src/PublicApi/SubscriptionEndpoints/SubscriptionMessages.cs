using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required]
    public string ProductHandle { get; init; } = string.Empty;
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse() { }
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }

    public required SubscriptionDetails Subscription { get; init; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionDetails> Subscriptions { get; init; }
}
