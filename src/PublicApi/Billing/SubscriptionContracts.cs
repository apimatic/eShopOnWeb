using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed record SubscribeRequest([Required, StringLength(200)] string PlanHandle);

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, int Interval, string IntervalUnit);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlan> Plans, string? Currency, bool IsTruncated);

public sealed record SubscriptionDetails(
    int Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string State,
    DateTimeOffset? NextBillingAt, int? Interval, string? IntervalUnit);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);

internal sealed class SubscriptionBillingException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
