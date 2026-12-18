using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed class BillingSubscription
{
    public int Id { get; init; }
    public int CustomerId { get; init; }
    public string? CustomerReference { get; init; }
    public string? Reference { get; init; }
    public int? ProductId { get; init; }
    public string? ProductHandle { get; init; }
    public string? ProductName { get; init; }
    public long PriceInCents { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
}
