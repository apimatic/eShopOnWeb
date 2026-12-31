using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire types for the operations used from maxio-spec/maxio/openapi.yaml, limited to the fields this
// integration needs. Names map to the spec's snake_case properties via MaxioClient's JSON naming policy.

/// <summary>Spec: Site-Response.yaml</summary>
public record MaxioSiteResponse(MaxioSite Site);

public record MaxioSite(string? Currency);

/// <summary>Spec: Product-Response.yaml</summary>
public record MaxioProductResponse(MaxioProduct Product);

/// <summary>Spec: Product.yaml</summary>
public record MaxioProduct(
    long Id,
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

/// <summary>Spec: Customer-Response.yaml</summary>
public record MaxioCustomerResponse(MaxioCustomer Customer);

/// <summary>Spec: Customer.yaml</summary>
public record MaxioCustomer(long Id, string? Reference);

/// <summary>Spec: Create-Customer-Request.yaml</summary>
public record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);

/// <summary>Spec: Create-Customer.yaml</summary>
public record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

/// <summary>Spec: Subscription-Response.yaml</summary>
public record MaxioSubscriptionResponse(MaxioSubscription? Subscription);

/// <summary>Spec: Subscription.yaml</summary>
public record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt,
    MaxioProduct? Product);

/// <summary>Spec: Create-Subscription-Request.yaml</summary>
public record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);

/// <summary>Spec: Create-Subscription.yaml</summary>
public record MaxioCreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
