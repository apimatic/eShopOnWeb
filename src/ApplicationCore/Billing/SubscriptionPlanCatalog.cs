using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionPlanCatalog
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; init; } = [];
    public bool Truncated { get; init; }
}
