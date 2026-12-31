using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The subset of the Maxio Advanced Billing API that this application uses.
// Property names are converted to and from snake_case by the serializer.
// Reference: https://developers.maxio.com/http

internal record MaxioProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record MaxioCustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id);

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioSubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    long? BalanceInCents,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

internal record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription);

internal record MaxioNewSubscription(
    string ProductHandle,
    long CustomerId,
    string PaymentCollectionMethod,
    string Reference);
