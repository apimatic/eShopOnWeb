using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// These wire records are internal. The HTTP endpoints expose only the app's small billing DTOs.
internal sealed record SiteResult(MaxioSite Site);
internal sealed record ProductFamilyResult(MaxioProductFamily ProductFamily);
internal sealed record ProductResult(MaxioProduct Product);
internal sealed record CustomerResult(MaxioCustomer Customer);
internal sealed record SubscriptionResult(MaxioSubscription Subscription);

internal sealed record MaxioSite(int Id, string Currency, bool? Test, bool RelationshipInvoicingEnabled);
internal sealed record MaxioProductFamily(int Id, string Handle);
internal sealed record MaxioProduct(int Id, string? Handle, string Name, string? Description, long? PriceInCents,
    int? Interval, string? IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard,
    bool? RequireBillingAddress, bool? RequireShippingAddress);
internal sealed record MaxioCustomer(int Id, string Reference);
internal sealed record MaxioSubscription(int Id, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, MaxioCustomer Customer, MaxioProduct Product, string? Reference);

internal sealed record CreateCustomerRequest(NewMaxioCustomer Customer);
internal sealed record NewMaxioCustomer(string Reference, string Email, string FirstName, string LastName);
internal sealed record CreateSubscriptionRequest(string UniquenessToken, NewMaxioSubscription Subscription);
internal sealed record NewMaxioSubscription(int CustomerId, int ProductId, string Reference, string PaymentCollectionMethod);

internal sealed class MaxioException(HttpStatusCode? statusCode, bool unavailable = false) : Exception("Maxio request failed.")
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public bool Unavailable { get; } = unavailable;
}

internal sealed class BillingException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
