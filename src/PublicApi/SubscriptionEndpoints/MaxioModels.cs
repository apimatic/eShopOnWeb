using System;
using System.Net;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record MaxioSite(
    [property: JsonRequired] long Id,
    [property: JsonRequired] string Currency,
    [property: JsonRequired] bool Test,
    [property: JsonRequired] bool RelationshipInvoicingEnabled);

internal sealed record MaxioFamily(string Handle);

internal sealed record MaxioProduct(
    string? Handle, string Name, string? Description,
    [property: JsonRequired] long PriceInCents,
    [property: JsonRequired] int Interval,
    [property: JsonRequired] string IntervalUnit,
    MaxioFamily ProductFamily, DateTimeOffset? ArchivedAt,
    bool RequireCreditCard, bool RequireShippingAddress);

internal sealed record MaxioCustomer([property: JsonRequired] long Id, string? Reference);

internal sealed record MaxioSubscription(
    [property: JsonRequired] long Id,
    string? Reference,
    [property: JsonRequired] string State,
    [property: JsonRequired] long ProductPriceInCents,
    string? Currency, DateTimeOffset? NextAssessmentAt, string PaymentCollectionMethod,
    MaxioProduct? Product, MaxioCustomer Customer);

internal sealed record MaxioSiteResponse([property: JsonRequired] MaxioSite Site);
internal sealed record MaxioProductResponse([property: JsonRequired] MaxioProduct Product);
internal sealed record MaxioCustomerResponse([property: JsonRequired] MaxioCustomer Customer);
internal sealed record MaxioSubscriptionResponse([property: JsonRequired] MaxioSubscription Subscription);

internal sealed class BillingException : Exception
{
    public BillingException(int statusCode, string message, HttpStatusCode? upstreamStatus = null)
        : base(message)
    {
        StatusCode = statusCode;
        UpstreamStatus = upstreamStatus;
    }

    public int StatusCode { get; }
    public HttpStatusCode? UpstreamStatus { get; }
}
