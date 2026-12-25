using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string ProductHandle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscribeRequest(
    [property: Required, StringLength(255)] string ProductHandle,
    [property: StringLength(100)] string? FirstName,
    [property: StringLength(100)] string? LastName);

public sealed record SubscriptionDetails(long Id, string? ProductHandle, string? PlanName, long? PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingDate);

internal sealed record EnrollmentResult(SubscriptionDetails Subscription, bool Created);
