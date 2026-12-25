using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// JSON uses Maxio's snake_case names. Keep these wire models out of the public API.
internal sealed record SiteEnvelope(MaxioSite Site);
internal sealed record FamilyEnvelope(MaxioFamily ProductFamily);
internal sealed record ProductEnvelope(MaxioProduct Product);
internal sealed record CustomerEnvelope(MaxioCustomer Customer);
internal sealed record SubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSite(long Id, string Currency, bool Test, bool? RelationshipInvoicingEnabled);
internal sealed record MaxioFamily(long Id, string Handle);
internal sealed record MaxioProduct(string Handle, string Name, string? Description, long? PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, MaxioFamily? ProductFamily,
    bool? RequireCreditCard, bool? RequireBillingAddress, bool? RequireShippingAddress);
internal sealed record MaxioCustomer(long Id, string Reference);
internal sealed record MaxioSubscription(long Id, string? Reference, string State, string? Currency,
    long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt, MaxioProduct? Product, MaxioCustomer? Customer);

internal sealed record CreateCustomerEnvelope(CreateCustomer Customer);
internal sealed record CreateCustomer(string Reference, string FirstName, string LastName, string Email);
internal sealed record CreateSubscriptionEnvelope(Guid UniquenessToken, CreateSubscription Subscription);
internal sealed record CreateSubscription(long CustomerId, string ProductHandle, string Reference,
    string PaymentCollectionMethod);
