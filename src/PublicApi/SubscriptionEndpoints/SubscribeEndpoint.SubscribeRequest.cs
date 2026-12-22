namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe request. ProductHandle is the stable plan handle from
/// GET /api/subscription-plans — never a numeric provider id, which the billing site
/// reassigns on re-seed. It is validated against the configured product family's plans
/// before any enrollment write.
/// </summary>
public class SubscribeRequest : BaseRequest
{
    public string ProductHandle { get; set; } = string.Empty;
}