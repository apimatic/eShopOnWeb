using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

// Subset of maxio-spec/maxio/components/schemas used by this integration.
// Never expose the wire models (especially customer and payment data) to API callers.
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval,
    string IntervalUnit, ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string? Reference);
internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(Subscription Subscription);
internal record Subscription(long Id, Customer? Customer, Product? Product, string State,
    long? ProductPriceInCents, string? Currency, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
// Bill by invoice rather than attempting an automatic charge without a payment profile.
internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference,
    string PaymentCollectionMethod = "remittance");

// Error-List-Response has an array; Customer-Error-Response also permits an object.
internal record ErrorResponse(JsonElement Errors);
