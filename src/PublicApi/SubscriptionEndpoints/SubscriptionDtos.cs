using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string? Handle,
    string? Name,
    long? PriceInCents,
    decimal Price,
    string? BillingInterval,
    int? PricePointId,
    bool RequiresPaymentMethod);

public sealed record SubscriptionDto(
    int? Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal Price,
    string? State,
    DateTimeOffset? NextBillingAt,
    string? Reference);

public sealed class SubscriptionPlansListResponse : BaseResponse
{
    public SubscriptionPlansListResponse()
    {
    }

    public SubscriptionPlansListResponse(Guid correlationId) : base(correlationId)
    {
    }

    public IReadOnlyList<SubscriptionPlanDto> Plans { get; set; } = Array.Empty<SubscriptionPlanDto>();
    public bool Truncated { get; set; }
}

public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse()
    {
    }

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionDto? Subscription { get; set; }
}

public sealed class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse()
    {
    }

    public MySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = Array.Empty<SubscriptionDto>();
}
