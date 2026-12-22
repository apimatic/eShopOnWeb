namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// The plan (product) handle to subscribe to. Optional — defaults to the standard plan
    /// when omitted. Must be a plan offered under the configured product family.
    /// </summary>
    public string? ProductHandle { get; set; }
}