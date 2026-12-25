using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class SubscribeRequest
{
    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string PlanHandle { get; init; } = string.Empty;
}
