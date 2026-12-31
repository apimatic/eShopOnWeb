using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Wire formats of the Maxio Advanced Billing API, limited to the fields this integration uses.
// Property names are mapped to snake_case by the serializer options in MaxioBillingGateway.

internal record SiteEnvelope(SiteContract Site);

internal record SiteContract(string Currency, bool RelationshipInvoicingEnabled);

internal record ProductEnvelope(ProductContract Product);

internal record ProductContract(
    string? Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(CustomerContract Customer);

internal record CustomerContract(long Id, string? Reference);

internal record CreateCustomerEnvelope(CreateCustomerContract Customer, string UniquenessToken);

internal record CreateCustomerContract(string Reference, string FirstName, string LastName, string Email);

internal record SubscriptionEnvelope(SubscriptionContract Subscription);

internal record SubscriptionContract(
    long Id,
    string? Reference,
    string State,
    long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    ProductContract? Product);

internal record CreateSubscriptionEnvelope(CreateSubscriptionContract Subscription, string UniquenessToken);

internal record CreateSubscriptionContract(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
