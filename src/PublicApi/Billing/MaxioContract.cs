using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Deliberate projections of maxio-spec/maxio/components/schemas (not public API DTOs).
internal sealed record ProductEnvelope([property: JsonRequired] MaxioProduct Product);
internal sealed record MaxioProduct(
    [property: JsonRequired] string Handle,
    [property: JsonRequired] string Name,
    [property: JsonRequired] long PriceInCents,
    [property: JsonRequired] int Interval,
    [property: JsonRequired] string IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool RequireCreditCard,
    bool RequireShippingAddress);

internal sealed record SiteEnvelope([property: JsonRequired] MaxioSite Site);
internal sealed record MaxioSite([property: JsonRequired] string Currency);

internal sealed record CustomerEnvelope([property: JsonRequired] MaxioCustomer Customer);
internal sealed record MaxioCustomer([property: JsonRequired] long Id, string? Reference);
internal sealed record CreateCustomerRequest(NewCustomer Customer);
internal sealed record NewCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record SubscriptionEnvelope([property: JsonRequired] MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    [property: JsonRequired] long Id,
    [property: JsonRequired] string State,
    [property: JsonRequired] long ProductPriceInCents,
    [property: JsonRequired] string Currency,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    MaxioCustomer Customer,
    MaxioSubscriptionProduct? Product,
    string? Reference);
internal sealed record MaxioSubscriptionProduct(string Handle, string Name);
internal sealed record CreateSubscriptionRequest(NewSubscription Subscription);
internal sealed record NewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
