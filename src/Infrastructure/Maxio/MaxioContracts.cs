using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Wire shapes of the Maxio Billing API, limited to the fields eShopOnWeb uses.
// Property names are mapped to snake_case by the serializer options.

internal record ProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? InitialChargeInCents,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record CreateCustomerEnvelope(CreateCustomer Customer, [property: JsonPropertyName("uniqueness_token")] string UniquenessToken);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

internal record CreateSubscriptionEnvelope(CreateSubscription Subscription, [property: JsonPropertyName("uniqueness_token")] string UniquenessToken);

internal record CreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
