using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// Projections of the corresponding *-Response and Create-*-Request schemas in maxio-spec.
internal sealed record ProductResponse(MaxioProduct Product);
internal sealed record SiteResponse(MaxioSite Site);
internal sealed record CustomerResponse(MaxioCustomer Customer);
internal sealed record SubscriptionResponse(MaxioSubscription Subscription);
internal sealed record CreateCustomerRequest(NewCustomer Customer);
internal sealed record NewCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record CreateSubscriptionRequest(NewSubscription Subscription);
internal sealed record NewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSubscriptionProduct(string? Handle, string? Name);
internal sealed record MaxioProduct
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

internal sealed record MaxioSubscription
{
    public required long Id { get; init; }
    public required string State { get; init; }
    public required long ProductPriceInCents { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public string? Currency { get; init; }
    public string? Reference { get; init; }
    public MaxioCustomer? Customer { get; init; }
    public MaxioSubscriptionProduct? Product { get; init; }
}
