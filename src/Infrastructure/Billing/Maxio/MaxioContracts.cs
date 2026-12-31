using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Maxio Advanced Billing payloads this integration uses.
// Property names map to snake_case; see MaxioBillingGateway.JsonOptions.

internal record SiteResponse(MaxioSite Site);
internal record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled);

internal record ProductResponse(MaxioProduct Product);
internal record MaxioProduct(
    long Id,
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerResponse(MaxioCustomer Customer);
internal record MaxioCustomer(long Id);

internal record CreateCustomerRequest(CreateCustomer Customer);
internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(
    long Id,
    string? Reference,
    string State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record CreateSubscriptionRequest(CreateSubscription Subscription);
internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
