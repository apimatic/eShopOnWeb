using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record MySubscriptionsResult(IReadOnlyList<SubscriptionDto> Subscriptions, bool Truncated);
