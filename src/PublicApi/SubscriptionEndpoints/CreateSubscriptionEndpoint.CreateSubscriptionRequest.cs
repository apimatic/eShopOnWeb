using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (from <c>GET /api/subscription-plans</c>). Required.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Optional billing first name, used only when the billing customer is first created.</summary>
    public string? FirstName { get; set; }

    /// <summary>Optional billing last name, used only when the billing customer is first created.</summary>
    public string? LastName { get; set; }

    // Set by the route from the authenticated caller; never bound from the request body.
    internal string UserName { get; set; } = string.Empty;
    internal string Email { get; set; } = string.Empty;
    internal CancellationToken RequestAborted { get; set; }
}
