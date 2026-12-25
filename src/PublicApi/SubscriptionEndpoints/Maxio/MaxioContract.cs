using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

// Narrow projections of maxio-spec/maxio/components/schemas. The wire naming policy is snake_case.
internal sealed record SiteResponse(Site Site);
internal sealed record Site(long Id, string Subdomain, string Currency, bool Test, bool? RelationshipInvoicingEnabled);
internal sealed record ProductFamily(string Handle);
internal sealed record ProductResponse(Product Product);
internal sealed record Product(string? Handle, string Name, string? Description, long? PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard, ProductFamily? ProductFamily);
internal sealed record CustomerResponse(Customer Customer);
internal sealed record Customer(long Id, string? Reference);
internal sealed record CreateCustomerRequest(NewCustomer Customer);
internal sealed record NewCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record SubscriptionResponse(Subscription Subscription);
internal sealed record Subscription(long Id, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, Product? Product, Customer Customer, string? Reference);
internal sealed record CreateSubscriptionRequest(NewSubscription Subscription);
internal sealed record NewSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
