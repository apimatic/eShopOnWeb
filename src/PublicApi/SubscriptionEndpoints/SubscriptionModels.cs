using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest
{
    [Required, StringLength(200)] public string ProductHandle { get; set; } = "";
    [Required, StringLength(200)] public string FirstName { get; set; } = "";
    [Required, StringLength(200)] public string LastName { get; set; } = "";
}

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents,
    int Interval, string IntervalUnit, string Currency);

public sealed record ShopperSubscription(long Id, string? ProductHandle, string? ProductName,
    long? PriceInCents, string Currency, string State, DateTimeOffset? NextBillingDate,
    int? Interval, string? IntervalUnit, string PaymentCollectionMethod);
