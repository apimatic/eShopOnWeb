using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(int Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingDate,
    string? Currency);

internal sealed class BillingException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;

    public static BillingException InvalidResponse() => new(502, "Billing returned an incomplete or inconsistent response.");
}
