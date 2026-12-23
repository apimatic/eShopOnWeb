using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire format of the parts of the Billing API the store uses. Property names are converted to snake_case.

internal record ProductEnvelope(ProductBody Product);

internal record ProductBody(
    string? Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    ProductFamilyBody? ProductFamily);

internal record ProductFamilyBody(string? Handle);

internal record CustomerEnvelope(CustomerBody Customer);

internal record CustomerBody(long Id, string? Reference);

internal record SubscriptionEnvelope(SubscriptionBody Subscription);

internal record SubscriptionBody(
    long Id,
    string State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    CustomerBody? Customer,
    ProductBody? Product);

internal record CreateCustomerRequest(NewCustomerBody Customer, [property: JsonPropertyName("uniqueness_token")] string UniquenessToken);

internal record NewCustomerBody(string FirstName, string LastName, string Email, string Reference);

internal record CreateSubscriptionRequest(NewSubscriptionBody Subscription, [property: JsonPropertyName("uniqueness_token")] string UniquenessToken);

internal record NewSubscriptionBody(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
