using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

public sealed record SubscriptionPlansResult
{
    public IReadOnlyList<SubscriptionPlanDto> Plans { get; init; } = [];
    public bool IsTruncated { get; init; }
}
