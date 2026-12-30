using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Field names follow the component schemas under maxio-spec/maxio/components/schemas.
// MaxioClient applies snake_case to both request and response records.
internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description, long PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard, bool RequireShippingAddress);

internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string State, long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt, MaxioCustomer Customer, MaxioProduct? Product, string? Reference, string Currency);
internal sealed record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(string ProductHandle, long CustomerId, string Reference,
    string PaymentCollectionMethod);

// Subscription errors are arrays of strings. Customer errors can also be an object with a customer message.
internal sealed record MaxioValidationError(JsonElement Errors);
