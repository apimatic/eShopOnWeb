using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Private wire contracts. Maxio uses snake_case and wraps its resources in named objects.
internal sealed record MaxioFamilyEnvelope(MaxioFamily? ProductFamily);
internal sealed record MaxioFamily(long Id, string? Handle, DateTimeOffset? ArchivedAt);
internal sealed record MaxioSiteEnvelope(MaxioSite? Site);
internal sealed record MaxioSite(string? Currency);
internal sealed record MaxioProductEnvelope(MaxioProduct? Product);
internal sealed record MaxioProduct(string? Handle, string? Name, string? Description, long? PriceInCents,
    int? Interval, string? IntervalUnit, DateTimeOffset? ArchivedAt, MaxioFamily? ProductFamily);
internal sealed record MaxioCustomerEnvelope(MaxioCustomer? Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSubscriptionEnvelope(MaxioSubscription? Subscription);
internal sealed record MaxioSubscription(long Id, string? Reference, string? State, string? Currency, long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt, string? PaymentCollectionMethod, MaxioProduct? Product, MaxioCustomer? Customer);
