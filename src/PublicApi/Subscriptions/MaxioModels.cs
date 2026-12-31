using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// The client models project only the fields used by this feature from maxio-spec/maxio.
internal sealed record MaxioSiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(long Id, string Currency, bool RelationshipInvoicingEnabled, bool Test);
internal sealed record MaxioProductEnvelope(MaxioProduct Product);
internal sealed record MaxioProduct(
    string? Handle,
    string Name,
    string? Description,
    [property: JsonRequired] long PriceInCents,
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
    [property: JsonRequired] long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? CurrentPeriodEndsAt,
    string? Reference,
    MaxioCustomer Customer,
    MaxioSubscriptionProduct? Product,
    string? PaymentCollectionMethod);

internal sealed record MaxioSubscriptionProduct(string? Handle, string Name, int Interval, string IntervalUnit);
internal sealed record MaxioCreateSubscriptionEnvelope(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReceivesInvoiceEmails);

internal sealed record MaxioErrorList(string[] Errors);
