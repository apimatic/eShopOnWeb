using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Projections of maxio-spec/maxio/components/schemas. Keep the wire envelopes and
// nullable fields here; a missing price must never become a zero-dollar plan.
internal record ProductResponse(Product? Product);
internal record Product(string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily);
internal record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);

internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string? Reference);

internal record SubscriptionResponse(Subscription? Subscription);
internal record Subscription(long Id, string? State, Customer? Customer, Product? Product,
    long? ProductPriceInCents, string? Currency, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);

// Error-List-Response and Customer-Error-Response: only the latter also permits {customer: ...}.
internal record ErrorResponse(JsonElement Errors);
