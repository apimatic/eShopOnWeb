using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire format of the parts of the Maxio Billing API this integration uses.
// Property names are mapped with JsonNamingPolicy.SnakeCaseLower.

internal sealed record MaxioSiteResponse(MaxioSite? Site);

internal sealed record MaxioSite(string? Currency);

internal sealed record MaxioProductResponse(MaxioProduct? Product);

internal sealed record MaxioProduct(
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

internal sealed record MaxioCustomerResponse(MaxioCustomer? Customer);

internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription? Subscription);

internal sealed record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    string? PaymentCollectionMethod,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    MaxioCustomer? Customer,
    MaxioProduct? Product);

internal sealed record MaxioCreateCustomerRequest(MaxioCustomerAttributes Customer);

internal sealed record MaxioCustomerAttributes(string FirstName, string LastName, string Email, string Reference);

internal sealed record MaxioCreateSubscriptionRequest(MaxioSubscriptionAttributes Subscription);

internal sealed record MaxioSubscriptionAttributes(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
