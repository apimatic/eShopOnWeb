using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Advanced Billing JSON resources this integration uses (https://developers.maxio.com).
// Property names map to snake_case on the wire.

internal sealed record MaxioSiteEnvelope(MaxioSite? Site);

internal sealed record MaxioSite(string? Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProductEnvelope(MaxioProduct? Product);

internal sealed record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    long? InitialChargeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    DateTimeOffset? ArchivedAt);

internal sealed record MaxioCustomerEnvelope(MaxioCustomer? Customer);

internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record MaxioCreateCustomerEnvelope(MaxioCreateCustomer Customer);

internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record MaxioSubscriptionEnvelope(MaxioSubscription? Subscription);

internal sealed record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long ProductPriceInCents,
    string? Currency,
    MaxioProduct? Product,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod);

internal sealed record MaxioCreateSubscriptionEnvelope(MaxioCreateSubscription Subscription);

internal sealed record MaxioCreateSubscription(
    string ProductHandle,
    long CustomerId,
    string PaymentCollectionMethod,
    string Reference);
