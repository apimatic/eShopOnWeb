namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Built server-side from the authenticated caller; never bound from user input.
/// </summary>
public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(string customerReference)
    {
        CustomerReference = customerReference;
    }

    public string CustomerReference { get; }
}