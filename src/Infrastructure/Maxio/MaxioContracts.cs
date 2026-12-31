using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The parts of the Maxio Advanced Billing API used by this application, in snake_case on the wire.
// Reference: https://developers.maxio.com/http/advanced-billing-api

internal static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

internal record SiteResponse(MaxioSite? Site);

internal record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled);

internal record ProductResponse(MaxioProduct? Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerResponse(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id);

internal record CreateCustomerRequest(NewMaxioCustomer Customer);

internal record NewMaxioCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? Reference,
    string? State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record CreateSubscriptionRequest(NewMaxioSubscription Subscription);

internal record NewMaxioSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
