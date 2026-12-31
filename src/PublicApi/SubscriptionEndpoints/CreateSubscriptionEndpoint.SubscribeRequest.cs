using System.ComponentModel.DataAnnotations;
using Microsoft.eShopWeb.PublicApi;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest : BaseRequest
{
    [Required]
    [StringLength(200)]
    public string? PlanHandle { get; set; }
}
