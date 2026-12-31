using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the schemas in maxio-spec/maxio/components/schemas that this application uses. Property names map to
// snake_case. Each type is named after its schema file.

internal record ProductResponse(Product Product);

internal record Product(
    string? Name,
    string? Handle,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    long? InitialChargeInCents,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record SiteResponse(Site Site);

internal record Site(string? Currency);

internal record CustomerResponse(Customer Customer);

internal record Customer(long Id);

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(Subscription Subscription);

internal record Subscription(
    long Id,
    string State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    Product? Product);

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
