using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of components/schemas in maxio-spec/maxio. Only deserialize billing fields we use.
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record CreateCustomer(string Reference, string Email, string FirstName, string LastName);

internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string State, DateTimeOffset? NextAssessmentAt, string? Currency,
    long? ProductPriceInCents, Customer Customer, Product? Product);
internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
