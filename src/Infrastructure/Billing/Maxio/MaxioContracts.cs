using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of Maxio's JSON that this integration uses. Names are mapped with a snake_case policy.

internal record MaxioProductEnvelope(MaxioProduct Product);

internal record MaxioProduct(
    long Id,
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record MaxioCustomerEnvelope(MaxioCustomer Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record MaxioSiteEnvelope(MaxioSite Site);

internal record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled);

internal record CreateCustomerRequest(CreateCustomer Customer, string UniquenessToken);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record CreateSubscriptionRequest(CreateSubscription Subscription, string UniquenessToken);

internal record CreateSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
