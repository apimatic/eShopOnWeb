using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Wire types for the fields used from maxio-spec/maxio/components/schemas.
internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);
internal sealed record MaxioProductFamilyResponse(MaxioProductFamily ProductFamily);
internal sealed record MaxioProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(
    string? Handle, string Name, string? Description, [property: JsonRequired] long PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, [property: JsonRequired] bool RequireCreditCard);

internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string Reference, string FirstName, string LastName, string Email);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    long Id, string? Reference, MaxioCustomer Customer, MaxioSubscribedProduct? Product, long? ProductPriceInCents,
    string Currency, string State, DateTimeOffset? NextAssessmentAt);
internal sealed record MaxioSubscribedProduct(string? Handle, string Name);
internal sealed record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(
    string Reference, long CustomerId, string ProductHandle, string PaymentCollectionMethod);

// Subscription errors use an array of strings. Customer errors can also be an object.
internal sealed record MaxioValidationResponse(JsonElement Errors);
