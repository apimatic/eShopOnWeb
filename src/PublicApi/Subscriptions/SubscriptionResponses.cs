using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int BillingInterval,
    string BillingIntervalUnit,
    bool RequiresCreditCard);

public sealed record SubscriptionResponse(
    int Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string? Currency,
    int BillingInterval,
    string BillingIntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    string? Reference);

public sealed class SubscribeToPlanRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("productHandle")]
    public string ProductHandle { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public System.Security.Claims.ClaimsPrincipal? Caller { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public System.Threading.CancellationToken CancellationToken { get; set; }
}

public sealed class MySubscriptionsRequest
{
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Security.Claims.ClaimsPrincipal? Caller { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public System.Threading.CancellationToken CancellationToken { get; set; }
}

internal sealed class MaxioCatalogException : Exception
{
    public MaxioCatalogException(string message) : base(message) { }
}
