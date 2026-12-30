using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? PlanHandle);

public sealed record SubscriptionPlanDto(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingAt);

internal enum SignupStatus { Created, Existing, PlanUnavailable, EmailRequired, Pending }

internal sealed record SignupResult(SignupStatus Status, SubscriptionDto? Subscription = null);
