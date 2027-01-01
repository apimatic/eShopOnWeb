using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite
{
    public required string Currency { get; init; }
    public bool? CustomerHierarchyEnabled { get; init; }
    public bool Test { get; init; }
}

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct
{
    public string? Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required long PriceInCents { get; init; }
    public required int Interval { get; init; }
    public required string IntervalUnit { get; init; }
    public bool RequireCreditCard { get; init; }
    public bool RequireBillingAddress { get; init; }
    public bool RequireShippingAddress { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer
{
    public required long Id { get; init; }
    public string? Reference { get; init; }
}

internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription
{
    public required long Id { get; init; }
    public required string State { get; init; }
    public required string Currency { get; init; }
    public string? Reference { get; init; }
    public MaxioCustomer? Customer { get; init; }
    public MaxioProduct? Product { get; init; }
    public long? ProductPriceInCents { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
}
