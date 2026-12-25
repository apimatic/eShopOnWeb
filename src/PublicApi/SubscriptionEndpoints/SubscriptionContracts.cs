using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string ProductHandle, string PlanName, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(int SubscriptionId, string ProductHandle, string PlanName,
    long? PriceInCents, string? Currency, string State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionPlans(IReadOnlyList<SubscriptionPlan> Items, bool IsComplete);
public sealed record MySubscriptions(IReadOnlyList<SubscriptionDetails> Items);
public sealed record SubscribeRequest(string? ProductHandle, string? FirstName, string? LastName);
public sealed record EnrollmentPending(string ProductHandle, string Status = "pending");

internal sealed class BillingFailure(int status, string code, string message, bool uncertain = false) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public bool Uncertain { get; } = uncertain;

    public static BillingFailure InvalidProviderData() => new(502, "billingResponseInvalid",
        "The billing service returned unexpected data.", uncertain: true);
}
