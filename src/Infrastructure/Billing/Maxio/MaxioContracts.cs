using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire contracts from the Maxio OpenAPI specification (components/schemas), limited to the
// fields this application reads or writes. Property names map to snake_case.

internal static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

internal record ProductResponse(Product? Product);

internal record Product(
    int Id,
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerResponse(Customer? Customer);

internal record Customer(int Id, string? Reference);

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(Subscription? Subscription);

internal record Subscription(
    int Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    Customer? Customer,
    Product? Product);

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(
    string ProductHandle,
    int CustomerId,
    string Reference,
    string? PaymentCollectionMethod);

internal record SiteResponse(Site? Site);

internal record Site(bool? RelationshipInvoicingEnabled);
