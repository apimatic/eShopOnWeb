using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// These are projections of the OpenAPI component schemas; unrelated fields are intentionally omitted.
internal sealed record SiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(int Id, string Currency, bool? Test);
internal sealed record ProductEnvelope(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description, long? PriceInCents,
    int? Interval, string? IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard,
    bool? RequireBillingAddress, bool? RequireShippingAddress, MaxioFamily ProductFamily);
internal sealed record MaxioFamily(string Handle);
internal sealed record CustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioCustomer(int Id, string? Reference);
internal sealed record CreateCustomerEnvelope(NewMaxioCustomer Customer);
internal sealed record NewMaxioCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record SubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(int Id, string State, long? ProductPriceInCents, string? Currency,
    DateTimeOffset? NextAssessmentAt, MaxioProduct? Product, MaxioCustomer Customer, string? Reference);
internal sealed record CreateSubscriptionEnvelope(NewMaxioSubscription Subscription);
internal sealed record NewMaxioSubscription(string ProductHandle, int CustomerId, string Reference,
    string PaymentCollectionMethod);
// Customer-Error-Response allows an object or array; Error-List-Response uses an array.
internal sealed record MaxioErrors(JsonElement Errors);
