using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public sealed class SubscriptionPlanDto
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public decimal Price { get; init; }
    public long PriceInCents { get; init; }
    public string Currency { get; init; } = string.Empty;
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public bool RequiresPaymentMethod { get; init; }
}

public class UserSubscriptionDto
{
    public long SubscriptionId { get; init; }
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }
    public string Currency { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
}

public sealed class MySubscriptionsResponse
{
    public IReadOnlyList<UserSubscriptionDto> Subscriptions { get; init; } = Array.Empty<UserSubscriptionDto>();
}

public sealed class SubscribeResponse : UserSubscriptionDto
{
    public bool Created { get; init; }
}

public sealed class SubscriptionErrorResponse
{
    public string Error { get; init; } = string.Empty;
}
