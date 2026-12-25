using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// JSON names are mapped by the transport's snake_case serialization policy.
internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool? RelationshipInvoicingEnabled);
internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string? Name, long? PriceInCents, int? Interval,
    string? IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(int Id, string? Reference);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(int Id, MaxioCustomer? Customer, MaxioProduct? Product, string? Reference,
    string? State, long? ProductPriceInCents, string? Currency, DateTimeOffset? NextAssessmentAt);

internal sealed record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(int CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
