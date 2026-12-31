using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Only the fields this application reads or writes. Names are mapped to snake_case by the serializer.

internal record MaxioProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily);

internal record MaxioProductFamily(string? Handle);

internal record MaxioCustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioSubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription, string UniquenessToken);

internal record MaxioNewSubscription(string ProductHandle, long CustomerId, string PaymentCollectionMethod);

internal record MaxioSiteEnvelope(MaxioSite? Site);

internal record MaxioSite(bool RelationshipInvoicingEnabled);
