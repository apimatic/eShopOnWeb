using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of the JSON envelopes in maxio-spec/maxio/components/schemas.
// Keep payment profiles and other personal data out of the application model.
internal record ProductResponse(Product Product);
internal record CustomerResponse(Customer Customer);
internal record SubscriptionResponse(Subscription Subscription);

internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);

internal record Customer(long Id, string? Reference);
internal record Subscription(long Id, string? Reference, Customer Customer, Product? Product,
    long? ProductPriceInCents, string Currency, string State, DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt);

internal record CreateCustomerRequest(CreateCustomer Customer);
internal record CreateCustomer(string Reference, string Email, string FirstName, string LastName);
internal record CreateSubscriptionRequest(CreateSubscription Subscription);
internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);

// Customer-Error-Response allows an object or an array. Error-List-Response uses an array.
internal record ErrorResponse(JsonElement Errors);
