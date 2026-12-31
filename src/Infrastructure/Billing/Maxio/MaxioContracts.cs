using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Maxio Advanced Billing OpenAPI schemas this integration uses. Property names map to
// the specification's snake_case names through MaxioBillingGateway's serializer options.

// Site-Response.yaml, Site.yaml
internal record MaxioSiteResponse(MaxioSite? Site);
internal record MaxioSite(string? Currency);

// Product-Response.yaml, Product.yaml
internal record MaxioProductResponse(MaxioProduct? Product);
internal record MaxioProduct
{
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
    public bool? RequireCreditCard { get; init; }
}

// Customer-Response.yaml, Customer.yaml
internal record MaxioCustomerResponse(MaxioCustomer? Customer);
internal record MaxioCustomer(long Id, string? Reference);

// Create-Customer-Request.yaml, Create-Customer.yaml
internal record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

// Subscription-Response.yaml, Subscription.yaml
internal record MaxioSubscriptionResponse(MaxioSubscription? Subscription);
internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public MaxioCustomer? Customer { get; init; }

    // Null for subscriptions built purely from components.
    public MaxioProduct? Product { get; init; }
}

// Create-Subscription-Request.yaml, Create-Subscription.yaml
internal record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal record MaxioCreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

// Error-List-Response.yaml, Customer-Error-Response.yaml: "errors" is a list of messages or an object of them.
internal record MaxioErrorResponse(JsonElement Errors);
