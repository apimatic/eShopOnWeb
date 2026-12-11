using System;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Base for subscription requests. The caller's identity always comes from the JWT, never from the body:
/// these members are filled by the route from the authenticated request and are not bound from JSON.
/// </summary>
public abstract class AuthenticatedRequest : BaseRequest
{
    [JsonIgnore]
    public ClaimsPrincipal Caller { get; set; } = new();

    [JsonIgnore]
    public CancellationToken RequestAborted { get; set; }
}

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

public class SubscriptionDto
{
    /// <summary>Maxio subscription id (null while the subscription is pending confirmation).</summary>
    public int? Id { get; set; }

    /// <summary>The reference eShopOnWeb sent to Maxio for this subscription.</summary>
    public string? Reference { get; set; }

    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>Maxio subscription state, verbatim (e.g. <c>active</c>, <c>past_due</c>, <c>canceled</c>).</summary>
    public string? State { get; set; }

    /// <summary>When Maxio will next bill this subscription (in the Maxio site's time zone offset).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto From(SubscriptionSnapshot s) => new()
    {
        Id = s.ProviderSubscriptionId,
        Reference = s.Reference,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PriceInCents,
        Price = s.PriceInCents / 100m,
        Currency = s.Currency,
        Interval = s.Interval,
        IntervalUnit = s.IntervalUnit,
        State = s.State,
        NextBillingAt = s.NextBillingAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CreatedAt = s.CreatedAt,
    };
}

public class PendingSubscriptionDto
{
    public string Reference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public DateTimeOffset RequestedAt { get; set; }
}
