using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio OpenAPI schemas this application reads or writes. Property names map to
// the specification's snake_case names through the client's JSON naming policy.

/// <summary>Product-Response.yaml</summary>
public record ProductResponse(Product? Product);

/// <summary>Product.yaml</summary>
public record Product(
    int Id,
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

/// <summary>Customer-Response.yaml</summary>
public record CustomerResponse(Customer? Customer);

/// <summary>Customer.yaml</summary>
public record Customer(int Id, string? Reference);

/// <summary>Create-Customer-Request.yaml</summary>
public record CreateCustomerRequest(CreateCustomer Customer);

/// <summary>Create-Customer.yaml</summary>
public record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

/// <summary>Subscription-Response.yaml</summary>
public record SubscriptionResponse(MaxioSubscription? Subscription);

/// <summary>Subscription.yaml</summary>
public record MaxioSubscription(
    int Id,
    string? State,
    string? Reference,
    long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    Product? Product);

/// <summary>Create-Subscription-Request.yaml</summary>
public record CreateSubscriptionRequest(CreateSubscription Subscription);

/// <summary>Create-Subscription.yaml</summary>
public record CreateSubscription(int CustomerId, string ProductHandle, string PaymentCollectionMethod, string Reference);
