using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of one of the plans returned by GET /api/subscription-plans.</summary>
    [Required]
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>Set by the endpoint from the JWT; never read from the body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string UserName { get; set; } = string.Empty;
}
