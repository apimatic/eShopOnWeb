namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public CreateSubscriptionRequest()
    {
    }

    public CreateSubscriptionRequest(string planHandle, string username)
    {
        PlanHandle = planHandle;
        Username = username;
    }

    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to, e.g. "eshop-pro".
    /// </summary>
    public string PlanHandle { get; init; } = string.Empty;

    /// <summary>
    /// The authenticated caller's username. Populated by the endpoint from the JWT;
    /// any value supplied in the request body is ignored.
    /// </summary>
    public string Username { get; init; } = string.Empty;
}