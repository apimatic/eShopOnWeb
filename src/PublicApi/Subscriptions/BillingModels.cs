using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest([Required, StringLength(255)] string PlanHandle);
public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit);
public sealed record SubscriptionDetails(int Id, string PlanHandle, string PlanName, long? PriceInCents,
    string? Currency, string? State, DateTimeOffset? NextBillingAt);
public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Items, bool IsPartial);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Items, bool IsPartial, IReadOnlyList<string> PendingPlanHandles);
public sealed record EnrollmentPending(string PlanHandle, string Status = "pending");

internal sealed record EnrollmentResult(SubscriptionDetails? Subscription, bool Created = false);
internal sealed record BillingPage<T>(IReadOnlyList<T> Items, bool IsPartial);
internal sealed class BillingFailure(int status, string title, int? upstreamStatus = null, bool definitive = false) : Exception(title)
{
    public int Status { get; } = status;
    public int? UpstreamStatus { get; } = upstreamStatus;
    public bool Definitive { get; } = definitive;
}
