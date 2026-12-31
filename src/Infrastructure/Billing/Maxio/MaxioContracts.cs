using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio OpenAPI schemas (maxio-spec/) that this integration reads or writes.
// Property names are mapped by MaxioJson's snake_case naming policy.

internal static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>Product-Response.yaml</summary>
internal sealed record ProductResponse(MaxioProduct? Product);

/// <summary>Product.yaml</summary>
internal sealed record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

/// <summary>Customer-Response.yaml</summary>
internal sealed record CustomerResponse(MaxioCustomer? Customer);

/// <summary>Customer.yaml</summary>
internal sealed record MaxioCustomer(long Id, string? Reference);

/// <summary>Create-Customer-Request.yaml</summary>
internal sealed record CreateCustomerRequest(CreateCustomer Customer);

/// <summary>Create-Customer.yaml</summary>
internal sealed record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

/// <summary>Subscription-Response.yaml</summary>
internal sealed record SubscriptionResponse(MaxioSubscription? Subscription);

/// <summary>Subscription.yaml</summary>
internal sealed record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    MaxioCustomer? Customer,
    MaxioProduct? Product);

/// <summary>Create-Subscription-Request.yaml</summary>
internal sealed record CreateSubscriptionRequest(CreateSubscription Subscription);

/// <summary>Create-Subscription.yaml</summary>
internal sealed record CreateSubscription(
    long CustomerId,
    string ProductHandle,
    string Reference,
    string PaymentCollectionMethod);
