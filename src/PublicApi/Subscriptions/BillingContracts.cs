using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(string PlanHandle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record BillingSubscription(int Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, int? Interval, string? IntervalUnit, string? State, DateTimeOffset? NextBillingDate);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);
public sealed record MySubscriptionsResponse(IReadOnlyList<BillingSubscription> Subscriptions, bool IsComplete);
public sealed record PendingSubscription(string Status, string PlanHandle);

public sealed class SubscribeRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; init; } = "";

    [StringLength(100)]
    public string? FirstName { get; init; }

    [StringLength(100)]
    public string? LastName { get; init; }
}

internal sealed class BillingException(int status, string message, bool definiteRefusal = false) : Exception(message)
{
    public int Status { get; } = status;
    public bool DefiniteRefusal { get; } = definiteRefusal;

    public static BillingException Unavailable(string message = "Subscription billing is temporarily unavailable.") => new(503, message);
    public static BillingException InvalidResponse() => new(502, "The billing provider returned an incomplete or unexpected response.");
    public static BillingException TimedOut() => new(504, "The billing provider did not respond in time.");
}
