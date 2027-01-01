using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSiteResponse(MaxioSite Site);

internal sealed class MaxioProduct
{
    public string? Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required long PriceInCents { get; init; }
    public required int Interval { get; init; }
    public required string IntervalUnit { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
    public bool RequireCreditCard { get; init; }
    public bool RequireShippingAddress { get; init; }
}

internal sealed class MaxioCustomer
{
    public required long Id { get; init; }
    public string? Reference { get; init; }
}

internal sealed class MaxioSubscription
{
    public required long Id { get; init; }
    public required string State { get; init; }
    public long? ProductPriceInCents { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public MaxioProduct? Product { get; init; }
    public MaxioCustomer? Customer { get; init; }
}

internal sealed class MaxioSite
{
    public required string Currency { get; init; }
    public required bool RelationshipInvoicingEnabled { get; init; }
}
