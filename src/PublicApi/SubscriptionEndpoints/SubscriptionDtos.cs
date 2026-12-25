using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string ProductHandle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(long Id, string? ProductHandle, string? PlanName, long? PriceInCents,
    string Currency, int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingDate);

public sealed class SubscribeRequest
{
    [Required, StringLength(255)]
    public string ProductHandle { get; init; } = string.Empty;

    [Required, StringLength(100)]
    public string FirstName { get; init; } = string.Empty;

    [Required, StringLength(100)]
    public string LastName { get; init; } = string.Empty;
}
