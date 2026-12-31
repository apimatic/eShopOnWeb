using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Maxio Advanced Billing API this integration reads and writes. Property names are
// mapped to snake_case by the serializer. Reference: https://developers.maxio.com/http

internal record MaxioSiteResponse(MaxioSite? Site);

internal record MaxioSite(string? Currency);

internal record MaxioProductResponse(MaxioProduct? Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily);

internal record MaxioProductFamily(string? Handle);

internal record MaxioCustomerRequest(MaxioNewCustomer Customer);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioCustomerResponse(MaxioCustomer? Customer);

internal record MaxioCustomer(long? Id, string? Reference);

internal record MaxioSubscriptionRequest(MaxioNewSubscription Subscription);

internal record MaxioNewSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);

internal record MaxioSubscriptionResponse(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long? Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    string? PaymentCollectionMethod,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    MaxioCustomer? Customer,
    MaxioProduct? Product);
