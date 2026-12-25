using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// Projections of the referenced schemas in maxio-spec/maxio/openapi.yaml. Keep wire DTOs
// separate from public DTOs; Maxio responses can include PII and payment profile metadata.
internal sealed record CustomerResponse(MaxioCustomer Customer);
internal sealed record ProductResponse(MaxioProduct Product);
internal sealed record SiteResponse(MaxioSite Site);
internal sealed record SubscriptionResponse(MaxioSubscription Subscription);

internal sealed record CreateCustomerRequest(NewCustomer Customer);
internal sealed record NewCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record CreateSubscriptionRequest(NewSubscription Subscription);
internal sealed record NewSubscription(long CustomerId, string ProductHandle, string Reference,
    string PaymentCollectionMethod);

internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSite(string Currency, bool Test);
internal sealed record MaxioProduct(string Handle, string Name, string? Description, long? PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard,
    bool RequireBillingAddress, bool RequireShippingAddress);
internal sealed record MaxioSubscription(long Id, string State, long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt, MaxioProduct? Product, MaxioCustomer Customer,
    string Currency, string? Reference);
