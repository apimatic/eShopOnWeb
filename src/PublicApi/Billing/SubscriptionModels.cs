using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed record Plan(string ProductHandle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public sealed record PlanList(IReadOnlyList<Plan> Plans, bool IsTruncated);
public sealed record SubscriptionDetails(int Id, Plan Plan, string? Currency, string State, DateTimeOffset? NextBillingDate);
public sealed record SubscriptionList(IReadOnlyList<SubscriptionDetails> Subscriptions);

internal sealed class BillingException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;

    public static BillingException InvalidResponse() => new(502, "Billing returned an incomplete response.");
    public static BillingException Pending() => new(409, "Enrollment is being confirmed. Check your subscriptions shortly.");
    public static BillingException Unconfirmed() => new(503, "Billing has not confirmed the request. Check your subscriptions shortly.");
}
