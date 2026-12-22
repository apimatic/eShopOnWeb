namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request to subscribe the authenticated user to a plan.
/// </summary>
public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to (see <c>GET /api/subscription-plans</c>).
    /// </summary>
    public string ProductHandle { get; set; } = string.Empty;

    /// <summary>Optional first name for the Maxio customer record; derived from the account when omitted.</summary>
    public string? FirstName { get; set; }

    /// <summary>Optional last name for the Maxio customer record; derived from the account when omitted.</summary>
    public string? LastName { get; set; }
}