using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The parts of the Maxio Advanced Billing JSON payloads this application uses.
// Property names map to snake_case through MaxioBillingGateway's serializer options.

internal record SiteResponse(MaxioSite? Site);

internal record MaxioSite(string? Currency);

internal record ProductResponse(MaxioProduct Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool? RequireCreditCard);

internal record CustomerResponse(MaxioCustomer Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record CreateCustomerRequest(NewCustomer Customer, string UniquenessToken);

internal record NewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record CreateSubscriptionRequest(NewSubscription Subscription, string UniquenessToken);

internal record NewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
