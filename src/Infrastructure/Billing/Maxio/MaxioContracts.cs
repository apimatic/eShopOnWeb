using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio Advanced Billing wire format this application uses.
// Property names map to snake_case through the serializer options of MaxioBillingGateway.

internal record MaxioProductEnvelope(MaxioProduct? Product);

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

internal record MaxioCustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer, string UniquenessToken);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioSubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    string? Currency,
    long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription, string UniquenessToken);

internal record MaxioNewSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);

internal record MaxioSiteEnvelope(MaxioSite? Site);

internal record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled);
