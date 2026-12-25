using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Only the fields used by eShop are deserialized. Never expose a raw Maxio response.
internal sealed record MaxioProductEnvelope(MaxioProduct Product);
internal sealed record MaxioCustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(string Currency);
internal sealed record MaxioProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal sealed record MaxioProduct(
    string? Handle, string Name, string? Description, long? PriceInCents, int? Interval,
    string? IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard, MaxioProductFamily? ProductFamily);
internal sealed record MaxioCustomer(long Id, string Reference);
internal sealed record MaxioSubscription(
    long Id, string? Reference, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, MaxioCustomer Customer, MaxioProduct? Product);

internal sealed record MaxioCreateCustomerEnvelope(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record MaxioCreateSubscriptionEnvelope(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(
    long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
