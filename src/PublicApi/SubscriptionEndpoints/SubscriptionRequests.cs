using System.Text.Json.Serialization;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body for subscribe and switch: the handle of the target plan.</summary>
public class PlanSelectionBody
{
    public string? PlanHandle { get; set; }

    // Accepted aliases for the same value.
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }
    public string? NewPlanHandle { get; set; }
    [JsonPropertyName("plan_handle")]
    public string? PlanHandleSnake { get; set; }

    public string? Resolve() => PlanHandle ?? NewPlanHandle ?? ProductHandle ?? Handle ?? PlanHandleSnake;
}

public class ListPlansRequest : BaseRequest { }

public class SubscribeRequest : BaseRequest
{
    public string UserName { get; set; } = "";
    public string? PlanHandle { get; set; }
}

public class MySubscriptionsRequest : BaseRequest
{
    public string UserName { get; set; } = "";
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public string UserName { get; set; } = "";
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
}

public class CancelSubscriptionRequest : BaseRequest
{
    public string UserName { get; set; } = "";
    public int SubscriptionId { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public System.Collections.Generic.IReadOnlyList<PlanDto> Plans { get; set; } = System.Array.Empty<PlanDto>();
    public bool IsComplete { get; set; } = true;
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public System.Collections.Generic.IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = System.Array.Empty<SubscriptionDto>();
}
