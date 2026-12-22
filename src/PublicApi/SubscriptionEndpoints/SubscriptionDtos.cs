using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan offered by eShopOnWeb, projected from a Maxio product in the
/// configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>The Maxio product handle (stable identifier used when subscribing).</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public long PriceInCents { get; set; }

    /// <summary>Human-readable recurring price, e.g. "$299.00".</summary>
    public string Price { get; set; } = string.Empty;

    /// <summary>Billing interval amount, e.g. 1.</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit, e.g. "month" or "day".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Readable interval, e.g. "per month".</summary>
    public string IntervalDisplay { get; set; } = string.Empty;

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    public long? InitialChargeInCents { get; set; }

    public bool Taxable { get; set; }

    /// <summary>Whether a payment method (credit card) is required to subscribe.</summary>
    public bool RequireCreditCard { get; set; }
}

/// <summary>A metered / add-on component available on the product family.</summary>
public class SubscriptionComponentDto
{
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Component kind, e.g. "metered_component".</summary>
    public string? Kind { get; set; }

    public string? PricingScheme { get; set; }

    public string? UnitName { get; set; }

    public string? UnitPrice { get; set; }
}

/// <summary>
/// A shopper's subscription, projected from a Maxio subscription. Surfaces the plan,
/// price, state and next-billing information the hero flow confirms back to the user.
/// </summary>
public class SubscriptionDto
{
    /// <summary>The Maxio subscription id.</summary>
    public long Id { get; set; }

    /// <summary>The reference eShopOnWeb uses to correlate this subscription with a user.</summary>
    public string? Reference { get; set; }

    /// <summary>Maxio subscription state, e.g. "active", "trialing", "canceled".</summary>
    public string? State { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Recurring price in cents for this subscription.</summary>
    public long PriceInCents { get; set; }

    public string Price { get; set; } = string.Empty;

    public string? IntervalUnit { get; set; }

    /// <summary>Outstanding balance in cents.</summary>
    public long BalanceInCents { get; set; }

    public string Balance { get; set; } = string.Empty;

    /// <summary>When the next charge / renewal is expected (next billing date).</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    public bool? CancelAtEndOfPeriod { get; set; }

    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Whether this subscription was created by this request (false when an existing one was returned).</summary>
    public bool Created { get; set; }
}

/// <summary>Request body for POST /api/subscriptions.</summary>
public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// The handle of the plan to subscribe to. When omitted, the first available plan in the
    /// configured product family is used.
    /// </summary>
    public string? ProductHandle { get; set; }
}

/// <summary>Response for GET /api/subscription-plans.</summary>
public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    public List<SubscriptionPlanDto> SubscriptionPlans { get; set; } = new List<SubscriptionPlanDto>();

    public List<SubscriptionComponentDto> Components { get; set; } = new List<SubscriptionComponentDto>();
}

/// <summary>Response for POST /api/subscriptions.</summary>
public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscribeResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();
}

/// <summary>Response for GET /api/my-subscriptions.</summary>
public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new List<SubscriptionDto>();
}