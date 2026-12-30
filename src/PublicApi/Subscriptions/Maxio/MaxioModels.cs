using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

// Wire models for the fields used from maxio-spec/maxio/components/schemas.
internal sealed record SiteResponse(MaxioSite Site);
internal sealed record MaxioSite([property: JsonRequired] long Id, [property: JsonRequired] string Currency,
    bool RelationshipInvoicingEnabled);

internal sealed record ProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(
    string? Handle,
    [property: JsonRequired] string Name,
    string? Description,
    [property: JsonRequired] long PriceInCents,
    [property: JsonRequired] int Interval,
    [property: JsonRequired] string IntervalUnit,
    DateTimeOffset? ArchivedAt,
    [property: JsonRequired] bool RequireCreditCard,
    bool RequireBillingAddress,
    bool RequireShippingAddress);

internal sealed record CustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer([property: JsonRequired] long Id, string? Reference);
internal sealed record CreateCustomerRequest(NewCustomer Customer);
internal sealed record NewCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record SubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    [property: JsonRequired] long Id,
    [property: JsonRequired] string State,
    MaxioProduct? Product,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    string? Reference);
internal sealed record CreateSubscriptionRequest(NewSubscription Subscription);
internal sealed record NewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

internal sealed record ErrorListResponse(string[] Errors)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}
