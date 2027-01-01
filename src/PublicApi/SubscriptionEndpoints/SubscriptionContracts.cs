using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Microsoft.eShopWeb.Infrastructure.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest([Required] string PlanHandle);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);

public sealed record SubscribeResponse(ShopperSubscription Subscription);

public sealed record MySubscriptionsResponse(IReadOnlyList<ShopperSubscription> Subscriptions);
