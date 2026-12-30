using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    [JsonIgnore]
    public Subscriber? Subscriber { get; init; }

    [JsonIgnore]
    public CancellationToken CancellationToken { get; init; }
}
