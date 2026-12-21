using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Stable Maxio product handle from GET /api/subscription-plans.</summary>
    [Required(AllowEmptyStrings = false)]
    public string? PlanHandle { get; set; }
}
