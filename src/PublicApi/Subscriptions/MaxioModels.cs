using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Wire projections of maxio-spec/maxio/components/schemas. Do not return these to callers.
internal sealed record SiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(long Id, string Currency, bool Test, bool RelationshipInvoicingEnabled);
internal sealed record ProductEnvelope(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description, long? PriceInCents,
    int Interval, string IntervalUnit, bool? RequireCreditCard, DateTimeOffset? ArchivedAt);
internal sealed record CustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record SubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string State, string? Reference, MaxioCustomer Customer,
    MaxioProduct? Product, long? ProductPriceInCents, string Currency, DateTimeOffset? NextAssessmentAt);
internal sealed record CreateCustomerEnvelope(NewMaxioCustomer Customer);
internal sealed record NewMaxioCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record CreateSubscriptionEnvelope(NewMaxioSubscription Subscription);
internal sealed record NewMaxioSubscription(string ProductHandle, long CustomerId, string Reference,
    string PaymentCollectionMethod);
internal sealed record MaxioErrorList(string[]? Errors);
