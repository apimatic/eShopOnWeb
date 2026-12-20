using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A purchasable plan from the configured Maxio product family.</summary>
public sealed class SubscriptionPlanDto
{
    public string? Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public string Price { get; set; } = string.Empty;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string? PricePointName { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}

/// <summary>The current state of the shopper's subscription as reported by Maxio.</summary>
public sealed class SubscriptionDto
{
    public string? Id { get; set; }
    public string? CustomerId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public string Price { get; set; } = string.Empty;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>Result of a subscribe request; <see cref="Created"/> is false when an existing
/// subscription was returned instead of a new one being created (for example a double-click).</summary>
public sealed class SubscribeResult
{
    public SubscribeResult(SubscriptionDto subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public SubscriptionDto Subscription { get; }
    public bool Created { get; }
}

public class SubscriptionPlanListRequest : BaseRequest
{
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
}

public class CreateSubscriptionRequest : BaseRequest
{
    [Required]
    public string PlanHandle { get; set; } = string.Empty;
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto? Subscription { get; set; }
    public bool Created { get; set; }
}

public class MySubscriptionListRequest : BaseRequest
{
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
