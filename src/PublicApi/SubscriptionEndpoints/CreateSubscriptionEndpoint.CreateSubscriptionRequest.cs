namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request for POST /api/subscriptions. Only <see cref="ProductHandle"/> comes from
/// the request body; <see cref="UserName"/> and <see cref="Email"/> are always
/// populated server-side from the verified JWT (and the identity store) and any
/// client-supplied values for them are overwritten before handling.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The stable API handle of the plan to subscribe to (from GET /api/subscription-plans).</summary>
    public string? ProductHandle { get; set; }

    /// <summary>The authenticated caller's user name. Never taken from the request body.</summary>
    public string? UserName { get; set; }

    /// <summary>The authenticated caller's email address. Never taken from the request body.</summary>
    public string? Email { get; set; }
}