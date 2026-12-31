using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>True when the billing provider had more plans than are listed here.</summary>
    public bool IsTruncated { get; set; }
}
