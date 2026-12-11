namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : AuthenticatedRequest
{
    /// <summary>Required. A plan handle returned by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Optional. Used only when the user's billing account is created (first subscription).</summary>
    public string? FirstName { get; set; }

    /// <summary>Optional. Used only when the user's billing account is created (first subscription).</summary>
    public string? LastName { get; set; }
}
