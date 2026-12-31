using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The subset of the schemas in maxio-spec/maxio/components/schemas this integration uses. Property names map to
// the spec's snake_case names through MaxioClient's serializer options.

// Product-Response.yaml / Product.yaml
public record MaxioProductResponse(MaxioProduct Product);

public record MaxioProduct
{
    public long Id { get; init; }
    public string? Name { get; init; }
    public string? Handle { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
    public bool RequireCreditCard { get; init; }
}

// Site-Response.yaml / Site.yaml
public record MaxioSiteResponse(MaxioSite Site);

public record MaxioSite
{
    public string? Currency { get; init; }
}

// Customer-Response.yaml / Customer.yaml
public record MaxioCustomerResponse(MaxioCustomer Customer);

public record MaxioCustomer
{
    public long Id { get; init; }
    public string? Reference { get; init; }
}

// Create-Customer-Request.yaml / Create-Customer.yaml
public record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);

public record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

// Subscription-Response.yaml / Subscription.yaml
public record MaxioSubscriptionResponse(MaxioSubscription Subscription);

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

    /// <summary>Null for subscriptions built only from components.</summary>
    public MaxioProduct? Product { get; init; }
}

// Create-Subscription-Request.yaml / Create-Subscription.yaml
public record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);

public record MaxioCreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
