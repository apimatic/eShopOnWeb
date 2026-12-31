using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The subset of Maxio's JSON resources this integration uses. Property names map to snake_case.
// Reference: https://developers.maxio.com/http/advanced-billing-api/api-endpoints

internal record MaxioSiteEnvelope(MaxioSite Site);

internal record MaxioSite(string Currency, bool? RelationshipInvoicingEnabled);

internal record MaxioProductEnvelope(MaxioProduct Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    long? InitialChargeInCents,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record MaxioCustomerEnvelope(MaxioCustomer Customer);

internal record MaxioCustomer(long Id);

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string State,
    string? Reference,
    string? Currency,
    long? ProductPriceInCents,
    long? BalanceInCents,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product)
{
    /// <summary>Maxio is still processing the signup.</summary>
    public bool IsPending => State == "pending";

    /// <summary>
    /// The subscription is over. Any other state, including on_hold and the dunning states, can still
    /// return to billing, so it counts as held by the shopper.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";
}

internal record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription, string UniquenessToken);

internal record MaxioNewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

internal record MaxioErrorList(string[]? Errors);
