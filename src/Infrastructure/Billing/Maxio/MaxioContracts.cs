using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Maxio OpenAPI schemas this integration uses. Property names map to the snake_case names of
// the specification through MaxioBillingGateway's serializer options. Each type notes the schema it mirrors.

/// <summary>Product-Response</summary>
internal record MaxioProductResponse(MaxioProduct? Product);

/// <summary>Product</summary>
internal record MaxioProduct
{
    public string? Name { get; init; }
    public string? Handle { get; init; }
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
    public bool? RequireCreditCard { get; init; }
}

/// <summary>Customer-Response</summary>
internal record MaxioCustomerResponse(MaxioCustomer? Customer);

/// <summary>Customer</summary>
internal record MaxioCustomer(long Id, string? Reference);

/// <summary>Create-Customer-Request</summary>
internal record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);

/// <summary>Create-Customer</summary>
internal record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

/// <summary>Subscription-Response</summary>
internal record MaxioSubscriptionResponse(MaxioSubscription? Subscription);

/// <summary>Subscription</summary>
internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public MaxioProduct? Product { get; init; }
}

/// <summary>Create-Subscription-Request</summary>
internal record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);

/// <summary>Create-Subscription</summary>
internal record MaxioCreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);

/// <summary>Site-Response</summary>
internal record MaxioSiteResponse(MaxioSite? Site);

/// <summary>Site</summary>
internal record MaxioSite(string? Currency);

/// <summary>
/// Error-List-Response and Customer-Error-Response: depending on the operation, errors is a list of messages,
/// an object of messages by field, or a single message.
/// </summary>
internal record MaxioErrorResponse(JsonElement Errors);
