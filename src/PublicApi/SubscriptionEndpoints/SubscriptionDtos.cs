using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(string ProductHandle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(long Id, string? ProductHandle, string PlanName, long PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingAt);

public sealed class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string ProductHandle { get; init; } = string.Empty;

    [StringLength(100)]
    public string? FirstName { get; init; }

    [StringLength(100)]
    public string? LastName { get; init; }
}
