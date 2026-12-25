using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest([Required, StringLength(255)] string PlanHandle);

public sealed record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit, bool CanSubscribeWithoutPaymentDetails);

public sealed record ShopperSubscription(int Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string State, DateTimeOffset? NextBillingDate);
