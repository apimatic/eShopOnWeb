using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas, serialized using snake_case.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);

internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard, bool RequireShippingAddress);

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string? Reference);
internal record CreateCustomer(string Reference, string Email, string FirstName, string LastName);
internal record CreateCustomerRequest(CreateCustomer Customer);

internal record SubscriptionResponse(Subscription Subscription);
internal record Subscription(long Id, string State, string Currency, long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt, Customer Customer,
    [property: JsonRequired] Product? Product);
internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
internal record CreateSubscriptionRequest(CreateSubscription Subscription);

// Customer-Error-Response allows either {customer: string} or an array.
// Error-List-Response for subscription validation contains an array.
internal record ErrorResponse(JsonElement Errors);
