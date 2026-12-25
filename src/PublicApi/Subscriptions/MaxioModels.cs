using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
}

public sealed record MaxioSite
{
    public long Id { get; init; }
    public bool RelationshipInvoicingEnabled { get; init; }
    public string? Currency { get; init; }
}

public sealed record SubscriptionPlan
{
    public long Id { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    // The product's default price, in the site's currency; Maxio does not include a currency on Product.
    public long? PriceInCents { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool? Taxable { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
}

public sealed record MaxioCustomer
{
    public long Id { get; init; }
    public string Reference { get; init; } = string.Empty;
    public string? Email { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
}

public sealed record MaxioSubscription
{
    public long Id { get; init; }
    public long CustomerId { get; init; }
    public string? Reference { get; init; }
    public string State { get; init; } = string.Empty;
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    // This is the subscription's recurring product price, not the current catalog price or total invoice.
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public bool? ReceivesInvoiceEmails { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    internal MaxioException(string message, HttpStatusCode? statusCode = null) : base(message)
    {
        StatusCode = statusCode;
    }
}
