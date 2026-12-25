using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed record MaxioProductResponse(MaxioProduct? Product);
internal sealed record MaxioProduct(long Id, string? Handle, string? Name, long? PriceInCents,
    int? Interval, string? IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard,
    MaxioProductFamily? ProductFamily);
internal sealed record MaxioProductFamily(string? Handle);
internal sealed record MaxioSiteResponse(MaxioSite? Site);
internal sealed record MaxioSite(string? Currency);
internal sealed record MaxioCustomerResponse(MaxioCustomer? Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription? Subscription);
internal sealed record MaxioSubscription(long Id, string? Reference, MaxioCustomer? Customer,
    MaxioProduct? Product, long? ProductPriceInCents, string? Currency, string? State, DateTimeOffset? NextAssessmentAt);
