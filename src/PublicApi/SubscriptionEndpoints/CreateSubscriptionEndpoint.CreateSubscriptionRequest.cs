using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Stable handle of a plan from GET /api/subscription-plans.</summary>
    [Required]
    public string PlanHandle { get; set; } = string.Empty;
}
