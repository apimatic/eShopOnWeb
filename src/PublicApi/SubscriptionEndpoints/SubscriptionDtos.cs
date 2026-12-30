using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal? Price { get; set; }
    public long? PriceInCents { get; set; }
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
    public int SubscriptionId { get; set; }
    public string State { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal? Price { get; set; }
    public long? PriceInCents { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    /// <summary>Set when a plan change is scheduled for the next renewal rather than already applied.</summary>
    public string? PendingPlanHandle { get; set; }
    /// <summary>How Maxio collects payment (e.g. <c>remittance</c>: invoiced, paid manually).</summary>
    public string? PaymentCollectionMethod { get; set; }

    public static SubscriptionDto From(CustomerSubscription s) => new()
    {
        SubscriptionId = s.Id,
        State = s.State,
        IsActive = s.IsActive,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PriceInCents,
        Price = s.PriceInCents / 100m,
        NextBillingAt = s.NextBillingAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
        PendingPlanHandle = s.PendingPlanHandle,
        PaymentCollectionMethod = s.PaymentCollectionMethod,
    };
}

/// <summary>Response of every subscription write (subscribe, switch, cancel).</summary>
public class SubscriptionWriteResponse : BaseResponse
{
    public SubscriptionWriteResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionWriteResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// <c>Performed</c> — carried out now; <c>AlreadyInEffect</c> — nothing to do (a repeat, e.g. a double-click);
    /// <c>ConfirmedAfterUnknownOutcome</c> — the connection failed but the change was confirmed afterwards.
    /// </summary>
    public string Outcome { get; set; } = string.Empty;

    public static SubscriptionWriteResponse From(Guid correlationId, SubscriptionWriteResult result) => new(correlationId)
    {
        Subscription = SubscriptionDto.From(result.Subscription),
        Outcome = result.Outcome.ToString(),
    };
}

/// <summary>JSON body of <c>POST /api/subscriptions</c>.</summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (one of <c>GET /api/subscription-plans</c>).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Alias of <see cref="PlanHandle"/>.</summary>
    public string? ProductHandle { get; set; }
}

/// <summary>JSON body of <c>POST /api/subscriptions/{subscriptionId}/switch</c>.</summary>
public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Handle of the new plan (one of <c>GET /api/subscription-plans</c>).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Alias of <see cref="PlanHandle"/>.</summary>
    public string? ProductHandle { get; set; }
}

/// <summary>What a subscription endpoint hands to its handler: the caller (from the token) and the inputs.</summary>
public class SubscriptionCommand : BaseRequest
{
    public SubscriptionCommand(BillingCustomer caller, CancellationToken cancellationToken, int subscriptionId = 0, string? planHandle = null)
    {
        Caller = caller;
        CancellationToken = cancellationToken;
        SubscriptionId = subscriptionId;
        PlanHandle = planHandle ?? string.Empty;
    }

    public BillingCustomer Caller { get; }
    public CancellationToken CancellationToken { get; }
    public int SubscriptionId { get; }
    public string PlanHandle { get; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>True when the plan list could not be read to the end and may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListMySubscriptionsResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
