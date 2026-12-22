using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (e.g. "eshop-pro"). Either this or PlanId is required.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Numeric id of the plan to subscribe to. Either this or PlanHandle is required.</summary>
    public long? PlanId { get; set; }

    /// <summary>User name resolved from the caller's JWT. Set by the endpoint, never by the client.</summary>
    [SwaggerSchema(ReadOnly = true)]
    public string? UserName { get; set; }
}