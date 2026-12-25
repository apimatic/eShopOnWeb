using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled);

public sealed record MaxioProductFamily(string? Handle);

public sealed record MaxioProduct(string? Handle, string? Name, string? Description, long? PriceInCents,
    int? Interval, string? IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard,
    MaxioProductFamily? ProductFamily);

public sealed record MaxioCustomer(long Id, string? Reference);

public sealed record MaxioSubscription(long Id, string? Reference, MaxioCustomer? Customer,
    MaxioProduct? Product, long? ProductPriceInCents, string? Currency, string? State,
    DateTimeOffset? NextAssessmentAt);
