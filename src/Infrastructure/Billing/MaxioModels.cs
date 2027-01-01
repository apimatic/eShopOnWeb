using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed record SiteResponse(Site Site);
internal sealed record Site(string Currency, [property: JsonRequired] bool RelationshipInvoicingEnabled);

internal sealed record ProductResponse(Product Product);
internal sealed record Family(string Handle);
internal sealed record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    Family ProductFamily, DateTimeOffset? ArchivedAt, bool? RequireCreditCard);

internal sealed record CustomerResponse(Customer Customer);
internal sealed record Customer(long Id, string Reference);

internal sealed record SubscriptionResponse(Subscription Subscription);
internal sealed record Subscription(long Id, Customer Customer, [property: JsonRequired] Product? Product, long? ProductPriceInCents,
    string Currency, string State, DateTimeOffset? NextAssessmentAt);
