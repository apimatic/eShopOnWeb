namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The <c>handle</c> of one of the plans returned by <c>GET api/subscription-plans</c>.</summary>
    public string? ProductHandle { get; set; }

    /// <summary>
    /// Optional. Used only the first time the caller subscribes, when their billing customer is created;
    /// eShopOnWeb accounts do not hold a name.
    /// </summary>
    public string? FirstName { get; set; }

    /// <summary>Optional. See <see cref="FirstName"/>.</summary>
    public string? LastName { get; set; }
}
