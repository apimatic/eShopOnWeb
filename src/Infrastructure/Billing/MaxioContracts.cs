using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The parts of the Maxio Advanced Billing JSON contract this integration uses, in snake_case on the wire.
// https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/overview

internal record MaxioSiteResponse(MaxioSite Site);

internal record MaxioSite(string? Currency);

internal record MaxioProductResponse(MaxioProduct Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record MaxioCustomerResponse(MaxioCustomer Customer);

internal record MaxioCustomer(long Id);

internal record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);

internal record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioSubscriptionResponse(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

internal record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);

internal record MaxioCreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
