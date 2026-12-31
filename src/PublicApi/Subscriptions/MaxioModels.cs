using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Wire models use the JSON names and envelopes in maxio-spec/maxio/openapi.yaml.
internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomerRequest(MaxioNewCustomer Customer);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscriptionRequest(MaxioNewSubscription Subscription);
internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioErrorList(string[] Errors);

internal sealed record MaxioSite(long Id, string Currency, bool RelationshipInvoicingEnabled);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record MaxioNewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);

internal sealed record MaxioProduct(string? Handle, string Name, string? Description, long PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard);

internal sealed record MaxioSubscription(long Id, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, MaxioProduct? Product, MaxioCustomer Customer, string? Reference);
