using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas, using snake_case on the wire.
internal record SiteResponse(Site Site);
internal record Site(string Currency);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard,
    bool RequireBillingAddress, bool RequireShippingAddress);

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string? Reference);
internal record CreateCustomerRequest(CreateCustomer Customer);
internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(Subscription Subscription);
internal record Subscription(long Id, string? Reference, Customer Customer, Product? Product, string Currency,
    string State, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
internal record CreateSubscriptionRequest(CreateSubscription Subscription);
internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference)
{
    // Invoice the customer instead of immediately attempting a card payment.
    public string PaymentCollectionMethod => "remittance";
}

// Error-List-Response and Customer-Error-Response share an envelope. Customer errors
// can also be an object instead of an array. Never expose provider messages to callers.
internal record ErrorResponse(JsonElement Errors);
