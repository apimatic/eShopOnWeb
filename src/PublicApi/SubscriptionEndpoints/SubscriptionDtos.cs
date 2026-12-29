using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to.</summary>
    public string? PlanHandle { get; set; }

    // Accepted aliases for the same value.
    [JsonPropertyName("productHandle")]
    public string? ProductHandle { get => null; set { PlanHandle ??= value; } }

    [JsonPropertyName("handle")]
    public string? Handle { get => null; set { PlanHandle ??= value; } }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to.</summary>
    public string? PlanHandle { get; set; }

    [JsonPropertyName("productHandle")]
    public string? ProductHandle { get => null; set { PlanHandle ??= value; } }

    [JsonPropertyName("newPlanHandle")]
    public string? NewPlanHandle { get => null; set { PlanHandle ??= value; } }

    [JsonPropertyName("handle")]
    public string? Handle { get => null; set { PlanHandle ??= value; } }
}
