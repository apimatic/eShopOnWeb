using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsRequest : BaseRequest
{
    [JsonIgnore]
    public string? UserName { get; set; }

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}
