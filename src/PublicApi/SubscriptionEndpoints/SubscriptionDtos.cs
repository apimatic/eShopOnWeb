using System;
using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A subscribable plan (Backing Maxio product in the configured product family).</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string? PricePointName { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}

/// <summary>The state of a subscription as reported by Maxio, the system of record.</summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public int CustomerId { get; set; }
    public string? CustomerReference { get; set; }
    public string? PaymentCollectionMethod { get; set; }
}

public sealed class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the desired plan. When omitted, the highest-priced active plan is used.</summary>
    public string? PlanHandle { get; set; }

    // Populated by the endpoint from the JWT and the request pipeline, never from the body.
    [JsonIgnore]
    public string UserName { get; set; } = string.Empty;

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}

public sealed class ListMySubscriptionsRequest : BaseRequest
{
    [JsonIgnore]
    public string UserName { get; set; } = string.Empty;

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}

public sealed class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public System.Collections.Generic.List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public sealed class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }
    public SubscribeResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>False when an existing subscription was returned (idempotent replay).</summary>
    public bool Created { get; set; }
}

public sealed class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public System.Collections.Generic.List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public sealed record SubscribeResult(SubscriptionDto Subscription, bool Created);

public sealed class PlanNotFoundException : Exception
{
    public PlanNotFoundException(string message) : base(message) { }
}

public sealed class SubscriptionUserNotFoundException : Exception
{
    public SubscriptionUserNotFoundException(string message) : base(message) { }
}
