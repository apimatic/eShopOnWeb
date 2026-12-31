using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The parts of Maxio's JSON that we use. Property names are mapped with JsonNamingPolicy.SnakeCaseLower.

internal record SiteEnvelope(MaxioSite? Site);
internal record MaxioSite(string? Currency);

internal record ProductEnvelope(MaxioProduct Product);
internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(MaxioCustomer Customer);
internal record MaxioCustomer(long Id);

internal record SubscriptionEnvelope(MaxioSubscription Subscription);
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

internal record CreateCustomerRequest(NewCustomer Customer, string UniquenessToken);
internal record NewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record CreateSubscriptionRequest(NewSubscription Subscription, string UniquenessToken);
internal record NewSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PaymentCollectionMethod);
