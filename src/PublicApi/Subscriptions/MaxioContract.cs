using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Projections of the referenced schemas in maxio-spec/maxio/components/schemas.
internal sealed record SiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);
internal sealed record ProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description,
    long PriceInCents, int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard);
internal sealed record CustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record CreateCustomerRequest(CreateCustomer Customer);
internal sealed record CreateCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record CreateSubscriptionRequest(CreateSubscription Subscription);
internal sealed record CreateSubscription(long CustomerId, string ProductHandle, string Reference,
    string PaymentCollectionMethod);
internal sealed record SubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, MaxioCustomer Customer, string? Reference,
    string State, string Currency, long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt, MaxioProduct? Product);
