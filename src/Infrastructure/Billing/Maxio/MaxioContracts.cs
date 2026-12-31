using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio Advanced Billing JSON contract this integration relies on.
// Property names map to snake_case; see https://developers.maxio.com.

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool? RequireCreditCard);

internal record MaxioProductEnvelope(MaxioProduct Product);

internal record MaxioSite(string? Currency);

internal record MaxioSiteEnvelope(MaxioSite Site);

internal record MaxioCustomer(long Id, string? Reference);

internal record MaxioCustomerEnvelope(MaxioCustomer Customer);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer);

/// <param name="Product">Null for subscriptions built purely from components.</param>
internal record MaxioSubscription(
    long Id,
    string State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);

/// <param name="PaymentCollectionMethod">Omitted from the request when null, which applies the site's default.</param>
internal record MaxioNewSubscription(
    string ProductHandle,
    string CustomerReference,
    string Reference,
    string? PaymentCollectionMethod);

internal record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription);
