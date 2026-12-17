using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanListResult(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);
