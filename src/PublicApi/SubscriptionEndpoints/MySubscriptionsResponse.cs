using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionSummaryResponse> Subscriptions);
