using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanInfo(string Handle, string? Name, string? Description, long? PriceInCents, string? Price,
    int? Interval, string? IntervalUnit);

public record PlanList(IReadOnlyList<PlanInfo> Plans, bool Truncated);

public record SubscriptionInfo(string? SubscriptionId, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Price, string? State, DateTimeOffset? NextBillingDate);

/// <summary>Failure of the billing provider, already shaped for the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
        => StatusCode = statusCode;
}
