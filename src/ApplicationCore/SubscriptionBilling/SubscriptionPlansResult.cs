using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public record SubscriptionPlansResult
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; init; } = [];

    public bool IsPartial { get; init; }
}
