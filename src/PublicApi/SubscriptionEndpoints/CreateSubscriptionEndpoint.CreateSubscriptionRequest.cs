using System.Security.Claims;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }

    public string? ProductHandle { get; set; }

    public string? Handle { get; set; }

    [JsonIgnore]
    public ClaimsPrincipal? User { get; set; }
}
