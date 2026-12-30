using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Input of an endpoint's <c>HandleAsync</c>: the HTTP request plus the authenticated caller.</summary>
public sealed record ListSubscriptionPlansQuery(CancellationToken RequestAborted);

public sealed record MySubscriptionsQuery(Subscriber Subscriber, CancellationToken RequestAborted);

public sealed record SubscribeCommand(Subscriber Subscriber, CreateSubscriptionRequest Request, CancellationToken RequestAborted);

public sealed record SwitchSubscriptionPlanCommand(Subscriber Subscriber, int SubscriptionId, SwitchSubscriptionPlanRequest Request, CancellationToken RequestAborted);

public sealed record CancelSubscriptionCommand(Subscriber Subscriber, int SubscriptionId, CancellationToken RequestAborted);
