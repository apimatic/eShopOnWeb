using System.Threading;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; init; }

    /// <summary>Populated server-side from the JWT; clients cannot supply it.</summary>
    [JsonIgnore]
    public string? UserName { get; set; }

    /// <summary>Populated server-side from the current HTTP request.</summary>
    [JsonIgnore]
    public CancellationToken RequestAborted { get; set; }

    public CreateSubscriptionRequest() { }

    public CreateSubscriptionRequest(string planHandle)
    {
        PlanHandle = planHandle;
    }
}
