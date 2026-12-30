using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Wire models contain the fields used from maxio-spec/maxio/components/schemas.
internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(
    string? Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool RequireCreditCard,
    bool RequireShippingAddress);

internal sealed record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(
    long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    long Id,
    MaxioCustomer Customer,
    MaxioProduct? Product,
    string State,
    long? ProductPriceInCents,
    string Currency,
    DateTimeOffset? NextAssessmentAt,
    string? Reference);

// Create Customer permits an object or an array of strings. Create Subscription uses the array.
internal sealed record MaxioValidationResponse(JsonElement Errors);
