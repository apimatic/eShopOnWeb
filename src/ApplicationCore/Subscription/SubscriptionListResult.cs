using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscription;

public sealed record SubscriptionListResult(
    IReadOnlyList<SubscriptionInfo> Subscriptions,
    bool IsTruncated);
