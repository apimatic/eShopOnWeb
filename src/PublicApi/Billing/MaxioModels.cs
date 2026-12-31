using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioSiteResponse(MaxioSite? Site);
internal sealed record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled);

internal sealed record MaxioProductResponse(MaxioProduct? Product);
internal sealed record MaxioProduct(string? Handle, string? Name, string? Description, long? PriceInCents,
    int? Interval, string? IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard);

internal sealed record MaxioCustomerResponse(MaxioCustomer? Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription? Subscription);
internal sealed record MaxioSubscription(long Id, string? Reference, MaxioCustomer? Customer, MaxioProduct? Product,
    long? ProductPriceInCents, string? Currency, string? State, DateTimeOffset? NextAssessmentAt);
