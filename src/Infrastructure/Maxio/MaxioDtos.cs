using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Wire-format DTOs for the Billing API. They intentionally mirror the API's
// snake_case payloads (see MaxioApiClient's JSON options) and are mapped to
// ApplicationCore models by MaxioBillingService.

public sealed class MaxioProductFamily
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
}

public sealed class MaxioProduct
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public bool? RequireCreditCard { get; set; }
    public bool? RequestCreditCard { get; set; }
    public bool? Taxable { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public MaxioProductFamily? ProductFamily { get; set; }
    public string? ProductPricePointHandle { get; set; }
    public string? ProductPricePointName { get; set; }
}

public sealed class MaxioCustomer
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Organization { get; set; }
}

public sealed class MaxioSubscription
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? Reference { get; set; }
    public MaxioProduct? Product { get; set; }
    public MaxioCustomer? Customer { get; set; }
    public long? ProductPriceInCents { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
}

public sealed class MaxioNewCustomer
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}

public sealed class MaxioNewSubscription
{
    public string ProductHandle { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string? PaymentCollectionMethod { get; set; }
}

public sealed class MaxioSite
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Subdomain { get; set; }
    public string? Currency { get; set; }
    public bool? RelationshipInvoicingEnabled { get; set; }
    public string? DefaultPaymentCollectionMethod { get; set; }
}

public sealed class ProductFamilyEnvelope
{
    public MaxioProductFamily? ProductFamily { get; set; }
}

public sealed class ProductEnvelope
{
    public MaxioProduct? Product { get; set; }
}

public sealed class CustomerEnvelope
{
    public MaxioCustomer? Customer { get; set; }
}

public sealed class SubscriptionEnvelope
{
    public MaxioSubscription? Subscription { get; set; }
}

public sealed class SiteEnvelope
{
    public MaxioSite? Site { get; set; }
}

public sealed class CreateCustomerRequest
{
    public MaxioNewCustomer Customer { get; set; } = new();
}

public sealed class CreateSubscriptionRequest
{
    public MaxioNewSubscription Subscription { get; set; } = new();
}