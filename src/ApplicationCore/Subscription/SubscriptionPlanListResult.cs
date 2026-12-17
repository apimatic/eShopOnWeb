using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscription;

public sealed record SubscriptionPlanListResult(
    IReadOnlyList<SubscriptionPlanInfo> Plans,
    bool IsTruncated);
