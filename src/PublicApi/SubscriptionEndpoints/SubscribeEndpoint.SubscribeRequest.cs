namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to, as listed by <c>GET /api/subscription-plans</c>. May be omitted
    /// only when the deployment configures a default plan.
    /// </summary>
    public string? PlanHandle { get; set; }

    /// <summary>Alias of <see cref="PlanHandle"/>, using the billing system's term for a plan.</summary>
    public string? ProductHandle { get; set; }

    /// <summary>Optional first name for the billing customer record; used only when that record is first created.</summary>
    public string? FirstName { get; set; }

    /// <summary>Optional last name for the billing customer record; used only when that record is first created.</summary>
    public string? LastName { get; set; }
}
