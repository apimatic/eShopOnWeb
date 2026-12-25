using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Microsoft.eShopWeb.Infrastructure.Billing;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; init; } = string.Empty;
}

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<BillingSubscription> Subscriptions);
