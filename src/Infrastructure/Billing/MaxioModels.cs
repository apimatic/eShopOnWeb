using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency);
internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);

internal sealed class MaxioProduct
{
    public string? Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required long PriceInCents { get; init; }
    public required int Interval { get; init; }
    public required string IntervalUnit { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
    public required bool RequireCreditCard { get; init; }
}

internal sealed class MaxioSubscription
{
    public required long Id { get; init; }
    public string? Reference { get; init; }
    public required MaxioCustomer Customer { get; init; }
    public MaxioProduct? Product { get; init; }
    public long? ProductPriceInCents { get; init; }
    public required string Currency { get; init; }
    public required string State { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
}
