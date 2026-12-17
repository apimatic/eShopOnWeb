using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlansResult(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);
