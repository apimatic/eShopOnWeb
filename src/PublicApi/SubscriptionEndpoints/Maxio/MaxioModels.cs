using System;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

// Projections of the envelopes and fields used from maxio-spec/maxio/openapi.yaml.
internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(
    string Handle, string Name, string? Description, long PriceInCents, int Interval,
    string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard);

internal sealed record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(
    string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    long Id, string State, long? ProductPriceInCents, string? Currency, DateTimeOffset? NextAssessmentAt,
    string? Reference, MaxioProduct? Product, MaxioCustomer Customer);

// The create customer operation also documents a field-keyed errors object.
internal sealed record MaxioErrorResponse(JsonElement Errors);
