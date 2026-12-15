using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanListResult
{
    public IReadOnlyList<PlanDto> Plans { get; set; } = new List<PlanDto>();
    public bool Truncated { get; set; }
}
