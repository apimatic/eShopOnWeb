using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Wire models for the Maxio Billing API. Property names follow Maxio's snake_case
/// JSON convention; see the maxio-docs Billing API reference for each endpoint.
/// </summary>
public sealed class MaxioProduct
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public bool RequireCreditCard { get; set; }
    public string? ArchivedAt { get; set; }
    public string? ProductPricePointHandle { get; set; }
}

public sealed class MaxioCustomer
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string Email { get; set; } = string.Empty;
}

public sealed class MaxioSubscription
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string State { get; set; } = string.Empty;
    public long ProductPriceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public MaxioProduct? Product { get; set; }
}

public sealed class MaxioSite
{
    public string Currency { get; set; } = "USD";
    public bool RelationshipInvoicingEnabled { get; set; }
    public string? DefaultPaymentCollectionMethod { get; set; }
}

public sealed class ProductWrapper
{
    public MaxioProduct Product { get; set; } = new();
}

public sealed class CustomerWrapper
{
    public MaxioCustomer Customer { get; set; } = new();
}

public sealed class SubscriptionWrapper
{
    public MaxioSubscription Subscription { get; set; } = new();
}

public sealed class SiteWrapper
{
    public MaxioSite Site { get; set; } = new();
}

public sealed class CreateCustomerBody
{
    public CustomerAttributes Customer { get; set; } = new();
    public string UniquenessToken { get; set; } = string.Empty;
}

public sealed class CustomerAttributes
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}

public sealed class CreateSubscriptionBody
{
    public SubscriptionAttributes Subscription { get; set; } = new();
    public string UniquenessToken { get; set; } = string.Empty;
}

public sealed class SubscriptionAttributes
{
    public string ProductHandle { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string PaymentCollectionMethod { get; set; } = string.Empty;
}
