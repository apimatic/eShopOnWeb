using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The subset of Maxio's JSON this application uses. Names map to snake_case (see MaxioBillingGateway).

internal record MaxioProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record MaxioCustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id);

internal record MaxioSubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    string? Currency,
    long? ProductPriceInCents,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record MaxioSiteEnvelope(MaxioSite? Site);

internal record MaxioSite(string? Currency);

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer, string UniquenessToken);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription, string UniquenessToken);

internal record MaxioNewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
