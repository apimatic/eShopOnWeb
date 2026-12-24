using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Wire projections from maxio-spec/maxio/components/schemas (snake_case).
internal record ProductResponse(Product Product);
internal record CustomerResponse(Customer Customer);
internal record SubscriptionResponse(Subscription Subscription);
internal record Customer(long Id, string? Reference);
internal record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, bool RequireBillingAddress, bool RequireShippingAddress,
    ProductFamily? ProductFamily);
internal record Subscription(long Id, string? State, Customer? Customer, Product? Product,
    long? ProductPriceInCents, string? Currency, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);

// Customer-Error-Response allows {customer: string} or string[]; Error-List-Response allows string[].
internal record ErrorResponse(JsonElement Errors);
