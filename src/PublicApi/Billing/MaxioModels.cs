using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Wire models for the fields this integration consumes in maxio-spec/maxio.
internal sealed record MaxioSiteResponse([property: JsonRequired] MaxioSite Site);
internal sealed record MaxioSite(
    long Id, [property: JsonRequired] string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProductResponse([property: JsonRequired] MaxioProduct Product);
internal sealed record MaxioProductFamily(string Handle);
internal sealed record MaxioProduct(
    string? Handle,
    [property: JsonRequired] string Name,
    string? Description,
    [property: JsonRequired] long PriceInCents,
    [property: JsonRequired] int Interval,
    [property: JsonRequired] string IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool RequireCreditCard,
    bool RequireBillingAddress,
    bool RequireShippingAddress,
    MaxioProductFamily? ProductFamily);

internal sealed record MaxioCustomerResponse([property: JsonRequired] MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record MaxioSubscriptionResponse([property: JsonRequired] MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    long Id,
    [property: JsonRequired] string State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    MaxioProduct? Product,
    MaxioCustomer? Customer,
    string? Reference);

internal sealed record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(
    string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

// Error-List-Response has an array of strings. Customer-Error-Response also permits an object.
internal sealed record MaxioErrorResponse(JsonElement Errors);
