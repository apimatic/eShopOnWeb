using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest([Required] string PlanHandle);

public sealed record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionSummary(int Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string? State, DateTimeOffset? NextBillingDate);

internal sealed class BillingRequestException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
