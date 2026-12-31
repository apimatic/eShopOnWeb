using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the schemas in maxio-spec/maxio/components/schemas that this integration uses.
// Property names map to the specification's snake_case names through the serializer's naming policy.

internal record SiteResponse(MaxioSite Site);

internal record MaxioSite(string Currency, bool? RelationshipInvoicingEnabled);

internal record ProductResponse(MaxioProduct Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    long? InitialChargeInCents,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerResponse(MaxioCustomer Customer);

internal record MaxioCustomer(long Id);

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(MaxioSubscription Subscription);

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

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
