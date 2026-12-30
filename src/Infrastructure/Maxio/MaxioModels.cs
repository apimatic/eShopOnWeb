using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Only fields used by the integration are deserialized. Never expose a billing payload to the API.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily ProductFamily);

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string State, DateTimeOffset? NextAssessmentAt,
    long? ProductPriceInCents, string Currency, [property: JsonRequired] Product? Product, Customer Customer);
