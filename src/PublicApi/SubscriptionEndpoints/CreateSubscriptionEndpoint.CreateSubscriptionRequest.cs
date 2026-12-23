namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to, as listed by <c>GET api/subscription-plans</c>.
    /// May be omitted when the deployment configures a default plan.
    /// </summary>
    public string? PlanHandle { get; set; }

    /// <summary>Optional first name for the billing record; defaults to the name part of the account's email.</summary>
    public string? FirstName { get; set; }

    /// <summary>Optional last name for the billing record.</summary>
    public string? LastName { get; set; }
}
