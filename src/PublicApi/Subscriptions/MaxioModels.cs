using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Wire models project the fields used from the corresponding Maxio OpenAPI schemas.
// MaxioClient uses snake_case for these records.
internal sealed record MaxioProductResponse(MaxioProduct Product);

internal sealed record MaxioProduct(
    string? Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool? RequireCreditCard);

internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string Reference, string FirstName, string LastName, string Email);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    long Id,
    string State,
    MaxioCustomer Customer,
    MaxioProduct? Product,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    string? Reference);

internal sealed record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(
    string Reference,
    string ProductHandle,
    long CustomerId,
    string PaymentCollectionMethod);

// Customer errors accept an object or an array. Subscription validation errors use an array.
internal sealed record MaxioValidationError(JsonElement Errors);
