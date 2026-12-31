using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Maxio Advanced Billing contract this application uses. Property names map to snake_case.
// Reference: https://developers.maxio.com/http/advanced-billing-api

internal record SiteResponse(MaxioSite? Site);

internal record MaxioSite(string? Currency);

internal record ProductResponse(MaxioProduct? Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    long? InitialChargeInCents,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerResponse(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id);

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    string? Currency,
    long? ProductPriceInCents,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
