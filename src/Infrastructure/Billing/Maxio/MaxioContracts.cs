using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the schemas in maxio-spec/maxio/components/schemas that this integration reads or
// writes. Property names map to the spec's snake_case names through the serializer's naming policy.

// Customer-Response.yaml / Customer.yaml
internal record CustomerResponse(CustomerModel? Customer);

internal record CustomerModel(long Id);

// Create-Customer-Request.yaml / Create-Customer.yaml
internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

// Product-Response.yaml / Product.yaml
internal record ProductResponse(ProductModel? Product);

internal record ProductModel(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    long? InitialChargeInCents,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

// Subscription-Response.yaml / Subscription.yaml
internal record SubscriptionResponse(SubscriptionModel? Subscription);

internal record SubscriptionModel(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    ProductModel? Product);

// Create-Subscription-Request.yaml / Create-Subscription.yaml
internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

// Site-Response.yaml / Site.yaml
internal record SiteResponse(SiteModel? Site);

internal record SiteModel(string? Currency, bool? RelationshipInvoicingEnabled);
