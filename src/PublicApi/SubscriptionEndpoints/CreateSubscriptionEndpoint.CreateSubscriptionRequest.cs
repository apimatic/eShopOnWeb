namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, as listed by <c>GET api/subscription-plans</c>.</summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional billing first name, used only when the shopper's billing customer record is first
    /// created. Defaults to the local part of the account's email address.
    /// </summary>
    public string? FirstName { get; set; }

    /// <summary>Optional billing last name, used only when the billing customer record is first created.</summary>
    public string? LastName { get; set; }
}
