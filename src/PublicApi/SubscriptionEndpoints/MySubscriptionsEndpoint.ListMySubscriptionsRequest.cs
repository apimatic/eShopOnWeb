using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    /// <summary>User name resolved from the caller's JWT. Set by the endpoint, never by the client.</summary>
    [SwaggerSchema(ReadOnly = true)]
    public string? UserName { get; set; }
}