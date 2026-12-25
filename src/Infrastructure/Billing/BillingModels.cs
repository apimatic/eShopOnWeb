using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }
}

public sealed record SubscriptionPlan(string Handle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);
public sealed record SubscriptionPlans(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
public sealed record SubscriptionDetails(int Id, string PlanHandle, string PlanName, long PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingAt);
public sealed record SubscriptionAccount(IReadOnlyList<SubscriptionDetails> Subscriptions,
    IReadOnlyList<string> PendingPlanHandles);
public sealed record SignupResult(SubscriptionDetails? Subscription, bool Created);

public sealed class BillingException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
