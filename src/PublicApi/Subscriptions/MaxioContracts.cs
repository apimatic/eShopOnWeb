using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Projections of the models in maxio-spec/maxio/components/schemas.
internal sealed record MaxioFamily(long Id, string Handle, DateTimeOffset? ArchivedAt);
internal sealed record MaxioProductEnvelope(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description, long? PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard, MaxioFamily? ProductFamily);
internal sealed record MaxioSiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(long Id, string Currency, bool RelationshipInvoicingEnabled);
internal sealed record MaxioCustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioCreateCustomerEnvelope(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string State, string? Reference, MaxioProduct? Product,
    MaxioCustomer? Customer, long? ProductPriceInCents, string Currency, DateTimeOffset? NextAssessmentAt);
internal sealed record MaxioCreateSubscriptionEnvelope(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(string ProductHandle, long CustomerId, string Reference,
    string PaymentCollectionMethod);
