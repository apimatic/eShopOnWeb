using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The parts of the schemas in maxio-spec/maxio/components/schemas that we use. Property names map to the
// spec's snake_case names through the serializer's naming policy (see MaxioBillingGateway).

// Product-Response.yaml, Product.yaml
internal record ProductResponse(MaxioProduct Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

// Site-Response.yaml, Site.yaml
internal record SiteResponse(MaxioSite Site);

internal record MaxioSite(string? Currency);

// Customer-Response.yaml, Customer.yaml
internal record CustomerResponse(MaxioCustomer Customer);

internal record MaxioCustomer(long Id);

// Create-Customer-Request.yaml, Create-Customer.yaml
internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

// Subscription-Response.yaml, Subscription.yaml
internal record SubscriptionResponse(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

// Create-Subscription-Request.yaml, Create-Subscription.yaml
internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
