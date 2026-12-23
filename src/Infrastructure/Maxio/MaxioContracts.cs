using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The subset of the Maxio Advanced Billing OpenAPI schemas this integration uses. Property names map to the
// spec's snake_case names through MaxioClient's serializer options.

/// <summary>Schema: Product-Response</summary>
public record MaxioProductResponse(MaxioProduct Product);

/// <summary>Schema: Product</summary>
public record MaxioProduct
{
    public long Id { get; init; }
    public string? Name { get; init; }
    public string? Handle { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
    public bool RequireCreditCard { get; init; }
}

/// <summary>Schema: Customer-Response</summary>
public record MaxioCustomerResponse(MaxioCustomer Customer);

/// <summary>Schema: Customer</summary>
public record MaxioCustomer
{
    public long Id { get; init; }
    public string? Reference { get; init; }
}

/// <summary>Schema: Create-Customer-Request</summary>
public record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);

/// <summary>Schema: Create-Customer</summary>
public record MaxioCreateCustomer
{
    public required string FirstName { get; init; }
    public required string LastName { get; init; }
    public required string Email { get; init; }
    public string? Reference { get; init; }
}

/// <summary>Schema: Subscription-Response</summary>
public record MaxioSubscriptionResponse(MaxioSubscription Subscription);

/// <summary>Schema: Subscription</summary>
public record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }

    /// <summary>Null for subscriptions built from components only.</summary>
    public MaxioProduct? Product { get; init; }
}

/// <summary>Schema: Create-Subscription-Request</summary>
public record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);

/// <summary>Schema: Create-Subscription</summary>
public record MaxioCreateSubscription
{
    public required string ProductHandle { get; init; }
    public required long CustomerId { get; init; }
    public string? Reference { get; init; }
    public string? PaymentCollectionMethod { get; init; }
}
