using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// JSON projections of the Maxio OpenAPI component schemas used by this integration.
internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);
internal sealed record MaxioProductFamilyResponse(MaxioProductFamily ProductFamily);
internal sealed record MaxioProductFamily(long Id, string Handle, DateTimeOffset? ArchivedAt);
internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description, long? PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, MaxioProductFamily ProductFamily,
    bool RequireCreditCard, bool RequireShippingAddress);

internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, MaxioCustomer Customer, MaxioProduct? Product, string? Reference);
internal sealed record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(long CustomerId, string ProductHandle, string Reference,
    string PaymentCollectionMethod);

internal sealed record MaxioErrorList(string[] Errors);
internal sealed record MaxioCustomerError(JsonElement Errors);
