using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

// Wire projections from maxio-spec/maxio/components/schemas. Only fields used by
// this integration are modeled; Maxio's envelopes are not exposed by PublicApi.
internal sealed record SiteEnvelope([property: JsonRequired] Site Site);
internal sealed record Site([property: JsonRequired] int Id, [property: JsonRequired] string Currency, [property: JsonRequired] bool Test);
internal sealed record ProductEnvelope([property: JsonRequired] Product Product);
internal sealed record Product(
    [property: JsonRequired] int Id,
    [property: JsonRequired] string Name,
    string? Handle,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool? RequireCreditCard);
internal sealed record CustomerEnvelope([property: JsonRequired] Customer Customer);
internal sealed record Customer([property: JsonRequired] int Id, string? Reference);
internal sealed record CreateCustomerRequest(CreateCustomer Customer);
internal sealed record CreateCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record SubscriptionEnvelope([property: JsonRequired] Subscription Subscription);
internal sealed record Subscription(
    [property: JsonRequired] int Id,
    [property: JsonRequired] string State,
    string? Reference,
    [property: JsonRequired] Customer Customer,
    Product? Product,
    long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    string? Currency);
internal sealed record CreateSubscriptionRequest(CreateSubscription Subscription);
internal sealed record CreateSubscription(string ProductHandle, int CustomerId, string Reference, string PaymentCollectionMethod);
internal sealed record ValidationError(JsonElement Errors);
