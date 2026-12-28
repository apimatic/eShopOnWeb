using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId, SubscriptionDto subscription) : base(correlationId)
    {
        Subscription = subscription;
    }
    public SubscriptionDto Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    /// <summary>True when the list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string? PlanHandle { get; set; }
}

public record SubscriptionCaller(string UserKey, string Email, string FirstName, string LastName);

public record PlanList(List<PlanDto> Plans, bool Truncated);

public record SubscriptionList(List<SubscriptionDto> Subscriptions, bool Truncated);

public enum SubscriptionFailure { NotFound, Invalid, Conflict, Rejected, Throttled, Timeout, Upstream, Unavailable }

/// <summary>A failure already translated to something safe to show a caller.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }
    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }
}
