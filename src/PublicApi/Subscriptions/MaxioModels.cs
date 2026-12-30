using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// The client uses Maxio's snake_case JSON naming policy for these wire types.
internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool? RelationshipInvoicingEnabled);

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description,
    long? PriceInCents, int? Interval, string? IntervalUnit, bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt, MaxioProductFamily? ProductFamily);
internal sealed record MaxioProductFamily(string Handle);

internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string Reference);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string State, long? ProductPriceInCents,
    string Currency, DateTimeOffset? NextAssessmentAt, MaxioProduct? Product, MaxioCustomer Customer);
internal sealed record MaxioCreateSubscription(long CustomerId, string ProductHandle, string Reference,
    string PaymentCollectionMethod);
