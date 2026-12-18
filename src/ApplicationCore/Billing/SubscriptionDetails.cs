using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed class SubscriptionDetails
{
    public long Id { get; init; }
    public long CustomerId { get; init; }
    public string Reference { get; init; } = string.Empty;
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public bool AlreadySubscribed { get; init; }
}

public sealed record SubscribeCommand(
    string CustomerReference,
    string Email,
    string DisplayName,
    string? ProductHandle,
    string? IdempotencyKey);
