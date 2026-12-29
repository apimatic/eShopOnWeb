using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    /// <summary>False when the read hit its page ceiling and the list is partial.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? NewPlanHandle { get; set; }
    /// <summary>Set from the route.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int SubscriptionId { get; set; }
}

public class SubscriptionException : Exception
{
    public SubscriptionException(int status, string message, bool ambiguous = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Ambiguous = ambiguous;
    }

    public int Status { get; }
    /// <summary>True when the provider may or may not have acted (timeout, dropped connection, unreadable 2xx).</summary>
    public bool Ambiguous { get; }
}

public class CancelMySubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
}

/// <summary>Who is calling and the services the handler needs (IEndpoint supports at most two request arguments).</summary>
public record CallerContext(string? UserName, SubscriptionService Service, System.Threading.CancellationToken Ct);
