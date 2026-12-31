using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The parts of the maxio-spec schemas this integration uses. Property names map to the spec's snake_case.
// Fields the spec leaves optional are nullable, whether or not Maxio returns them in practice.

/// <summary>Site-Response.yaml</summary>
internal record SiteResponse(MaxioSite? Site);

/// <summary>Site.yaml</summary>
internal record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled);

/// <summary>Product-Response.yaml</summary>
internal record ProductResponse(MaxioProduct? Product);

/// <summary>Product.yaml</summary>
internal record MaxioProduct(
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

/// <summary>Customer-Response.yaml</summary>
internal record CustomerResponse(MaxioCustomer? Customer);

/// <summary>Customer.yaml</summary>
internal record MaxioCustomer(long Id, string? Reference);

/// <summary>Create-Customer-Request.yaml</summary>
internal record CreateCustomerRequest(CreateCustomer Customer);

/// <summary>Create-Customer.yaml</summary>
internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

/// <summary>Subscription-Response.yaml</summary>
internal record SubscriptionResponse(MaxioSubscription? Subscription);

/// <summary>Subscription.yaml</summary>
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

/// <summary>Create-Subscription-Request.yaml</summary>
internal record CreateSubscriptionRequest(CreateSubscription Subscription);

/// <summary>Create-Subscription.yaml</summary>
internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
