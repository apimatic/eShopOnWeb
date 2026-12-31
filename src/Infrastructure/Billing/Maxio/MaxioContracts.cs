using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire shapes of the Maxio REST API, limited to the fields this integration uses.
// Property names are converted to snake_case by the serializer.

internal record SiteEnvelope(MaxioSite? Site);

internal record MaxioSite(string? Currency, bool RelationshipInvoicingEnabled);

internal record ProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily);

internal record MaxioProductFamily(string? Handle);

internal record CustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record SubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    long ProductPriceInCents,
    string? Currency,
    string? Reference,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

internal record CreateCustomerBody(NewCustomer Customer, string UniquenessToken);

internal record NewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record CreateSubscriptionBody(NewSubscription Subscription, string UniquenessToken);

internal record NewSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
