using System;

// Wire shapes for the parts of the Maxio Advanced Billing API used here. Names follow the schemas
// in maxio-spec/ (serialized in snake_case); properties that are not needed are left out.
namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Product-Response.yaml / Product.yaml
internal record MaxioProductResponse(MaxioProduct? Product);

internal record MaxioProduct(
    int Id,
    string? Name,
    string? Handle,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily);

// Product-Family.yaml
internal record MaxioProductFamily(string? Handle);

// Create-Customer-Request.yaml / Create-Customer.yaml
internal record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);

internal record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

// Customer-Response.yaml / Customer.yaml
internal record MaxioCustomerResponse(MaxioCustomer? Customer);

internal record MaxioCustomer(int Id, string? Reference);

// Create-Subscription-Request.yaml / Create-Subscription.yaml
internal record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);

internal record MaxioCreateSubscription(
    string ProductHandle,
    int CustomerId,
    string Reference,
    string? PaymentCollectionMethod);

// Subscription-Response.yaml / Subscription.yaml
internal record MaxioSubscriptionResponse(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    int Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    MaxioProduct? Product);

// Site-Response.yaml / Site.yaml
internal record MaxioSiteResponse(MaxioSite? Site);

internal record MaxioSite(bool? RelationshipInvoicingEnabled);
