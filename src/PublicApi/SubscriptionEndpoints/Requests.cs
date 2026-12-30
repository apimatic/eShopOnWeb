namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    /// <summary>Route value, set by the endpoint.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
}

public class CancelSubscriptionRequest : BaseRequest
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int SubscriptionId { get; set; }
}

public class ListPlansRequest : BaseRequest { }

public class ListMySubscriptionsRequest : BaseRequest { }
