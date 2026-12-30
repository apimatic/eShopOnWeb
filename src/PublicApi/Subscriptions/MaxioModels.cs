using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Wire models for the operations used from maxio-spec/maxio/openapi.yaml.
internal sealed record SiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(int Id, string Currency, bool RelationshipInvoicingEnabled);

internal sealed record ProductEnvelope(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description,
    long PriceInCents, int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard);

internal sealed record CustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioCustomer(int Id, string? Reference);
internal sealed record CreateCustomerEnvelope(CreateCustomer Customer);
internal sealed record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record SubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(int Id, string State, MaxioCustomer Customer, MaxioProduct? Product,
    long? ProductPriceInCents, DateTimeOffset? CurrentPeriodEndsAt, string Currency, string? Reference);
internal sealed record CreateSubscriptionEnvelope(CreateSubscription Subscription);
internal sealed record CreateSubscription(string ProductHandle, int CustomerId, string Reference, string PaymentCollectionMethod);

internal sealed record SubscriptionErrorResponse([property: JsonRequired] string[]? Errors, string? ActionLink);
