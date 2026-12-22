namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The authenticated caller's username (JWT name claim). The route handler sets it from the
    /// token; any value supplied in the request body is overwritten and never trusted.
    /// </summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Handle of the plan to subscribe to (a product of the configured family), e.g. from GET /api/subscription-plans.</summary>
    public string? ProductHandle { get; set; }

    /// <summary>Optional handle of a specific price point of the plan; when omitted the plan's default price point applies.</summary>
    public string? ProductPricePointHandle { get; set; }
}