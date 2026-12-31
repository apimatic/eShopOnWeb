using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the OpenAPI schemas (maxio-spec/) that this application reads or writes.
// Property names map to the wire format with the snake_case naming policy.

// components/schemas/Product-Response.yaml, Product.yaml
internal record ProductResponse(MaxioProduct? Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool RequireCreditCard);

// components/schemas/Customer-Response.yaml, Customer.yaml
internal record CustomerResponse(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id, string? Reference);

// components/schemas/Create-Customer-Request.yaml, Create-Customer.yaml
internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

// components/schemas/Subscription-Response.yaml, Subscription.yaml
internal record SubscriptionResponse(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    string? PaymentCollectionMethod,
    string? Reference,
    MaxioProduct? Product);

// components/schemas/Create-Subscription-Request.yaml, Create-Subscription.yaml
internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
