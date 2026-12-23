using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio Advanced Billing JSON contract this integration uses.
// Property names map to snake_case through MaxioJson.Options.
// Reference: https://developers.maxio.com/http

internal static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

internal record ProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily);

internal record MaxioProductFamily(string? Handle);

internal record CustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record CreateCustomerEnvelope(CreateCustomerBody Customer);

internal record CreateCustomerBody(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? Reference,
    string? State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record CreateSubscriptionEnvelope(CreateSubscriptionBody Subscription);

internal record CreateSubscriptionBody(string ProductHandle, long CustomerId, string PaymentCollectionMethod, string Reference);
