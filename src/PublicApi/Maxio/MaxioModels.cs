using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

// Wire models project the fields used from maxio-spec/maxio/components/schemas.
internal sealed record MaxioSiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProductEnvelope(MaxioProduct Product);
internal sealed record MaxioProduct(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool RequireCreditCard);

internal sealed record MaxioCustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioCreateCustomerEnvelope(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    long Id,
    string State,
    string Currency,
    long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    string? Reference,
    MaxioCustomer Customer,
    MaxioProduct? Product);

internal sealed record MaxioCreateSubscriptionEnvelope(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(
    long CustomerId,
    string ProductHandle,
    string Reference,
    string PaymentCollectionMethod);

internal sealed record MaxioErrorList([property: JsonRequired] string[] Errors);
