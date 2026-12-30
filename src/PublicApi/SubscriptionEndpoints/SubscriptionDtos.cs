using System;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A plan the shopper can subscribe to.</summary>
public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
    };
}

/// <summary>One of the shopper's subscriptions.</summary>
public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    /// <summary>Maxio subscription state, e.g. <c>active</c>, <c>canceled</c>.</summary>
    public string State { get; set; } = string.Empty;
    /// <summary>When the next regularly scheduled charge will be attempted (null once the subscription has ended).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    public static SubscriptionDto From(CustomerSubscription subscription) => new()
    {
        Id = subscription.Id,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents / 100m,
        State = subscription.State,
        NextBillingAt = subscription.NextBillingAt,
        CanceledAt = subscription.CanceledAt,
    };
}

/// <summary>
/// Base for subscription requests: carries the authenticated caller (taken from the JWT, never from the body)
/// and the request's abort token.
/// </summary>
public abstract class SubscriptionRequestBase : BaseRequest
{
    [JsonIgnore]
    public string UserName { get; set; } = string.Empty;

    [JsonIgnore]
    public CancellationToken RequestAborted { get; set; }
}

/// <summary>The result of a subscribe, switch or cancel.</summary>
public class SubscriptionChangeResponse : BaseResponse
{
    public SubscriptionChangeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionChangeResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// <c>false</c> when the subscription was already in the requested state (e.g. a repeated click), so
    /// nothing was changed.
    /// </summary>
    public bool Changed { get; set; }
}
