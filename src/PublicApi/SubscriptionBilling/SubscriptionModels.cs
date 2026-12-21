using System;
using System.Collections.Generic;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public long? DefaultPricePointId { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}

public sealed class SubscriptionDto
{
    public long Id { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string PriceInterval { get; set; } = string.Empty;
    public long? PricePointId { get; set; }
    public string? PricePointName { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public long CustomerId { get; set; }
    public string CustomerReference { get; set; } = string.Empty;
}

public sealed class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public sealed class SubscriptionPlansResponse : BaseResponse
{
    public SubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionPlansResponse() { }

    public IReadOnlyList<SubscriptionPlanDto> Plans { get; set; } = Array.Empty<SubscriptionPlanDto>();
}

public sealed class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }
    public SubscribeResponse() { }

    /// <summary>True when this call created the subscription; false when an existing one was returned.</summary>
    public bool Created { get; set; }

    public SubscriptionDto? Subscription { get; set; }
}

public sealed class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }

    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = Array.Empty<SubscriptionDto>();
}

internal static class PriceFormatting
{
    public static string Interval(int? interval, string? unit) =>
        interval is > 0 && !string.IsNullOrWhiteSpace(unit)
            ? $"{interval} {unit!.ToLowerInvariant()}{(interval == 1 ? string.Empty : "s")}"
            : string.Empty;

    public static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
}
