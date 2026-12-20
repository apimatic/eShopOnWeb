using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlanDto
{
    public int ProductId { get; set; }
    public string ProductHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public int PricePointId { get; set; }
    public string? PricePointHandle { get; set; }
    public string PricePointName { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public long PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string? ProductHandle { get; set; }
    public string PlanName { get; set; } = string.Empty;
    public int? PricePointId { get; set; }
    public string PricePointName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public string? State { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
}

public sealed class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionPlanListResponse()
    {
    }

    public IReadOnlyList<SubscriptionPlanDto> Plans { get; set; } = Array.Empty<SubscriptionPlanDto>();
}

public sealed class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Stable API handle of the product to subscribe to, from GET /api/subscription-plans.</summary>
    [Required(AllowEmptyStrings = false)]
    public string PlanHandle { get; set; } = string.Empty;
}

public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when this request created the subscription, false when an existing one was returned.</summary>
    public bool Created { get; set; }
}

public sealed class MySubscriptionListResponse : BaseResponse
{
    public MySubscriptionListResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionListResponse()
    {
    }

    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = Array.Empty<SubscriptionDto>();
}
