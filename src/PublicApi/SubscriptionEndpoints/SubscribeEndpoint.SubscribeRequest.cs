namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. The plan handle identifies a product
/// in the configured Maxio product family; the user identity comes from the JWT.
/// </summary>
public class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}
