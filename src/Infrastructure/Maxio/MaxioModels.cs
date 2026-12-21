using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Shared JSON options for the Maxio Billing API. Maxio uses snake_case
/// attribute names on the wire; our models use .NET naming conventions.
/// </summary>
public static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };
}

/// <summary>A Maxio product family (catalog grouping of plans/products).</summary>
public class MaxioProductFamily
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>A Maxio product (subscription plan) within a product family.</summary>
public class MaxioProduct
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? InitialChargeInCents { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool Taxable { get; set; }
    public long? DefaultProductPricePointId { get; set; }
    public int? ExpirationInterval { get; set; }
    public string? ExpirationIntervalUnit { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>A Maxio customer.</summary>
public class MaxioCustomer
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Organization { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>Product reference embedded in a Maxio subscription payload.</summary>
public class MaxioProductRef
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
}

/// <summary>A Maxio subscription.</summary>
public class MaxioSubscription
{
    public long Id { get; set; }
    public string? State { get; set; }
    public string? Reference { get; set; }
    public long BalanceInCents { get; set; }
    public long ProductPriceInCents { get; set; }
    public long? ProductPricePointId { get; set; }
    public MaxioProductRef? Product { get; set; }
    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? TrialStartedAt { get; set; }
    public DateTimeOffset? TrialEndedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary>
    /// Subscription states after which a subscription is considered finished;
    /// a new subscription may be created once the current one reached any of them.
    /// </summary>
    public static readonly HashSet<string> EndOfLifeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "trial_ended", "failed_to_create"
    };

    /// <summary>True when the subscription still occupies the customer's slot for its product.</summary>
    [JsonIgnore]
    public bool IsActiveOrInProgress =>
        State is not null && !EndOfLifeStates.Contains(State);
}

/// <summary>Request payload for creating a Maxio customer.</summary>
public class MaxioCreateCustomerRequest
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Organization { get; set; }

    /// <summary>Unique identifier from the calling application; Maxio enforces uniqueness.</summary>
    public string? Reference { get; set; }
}

/// <summary>Request payload for creating a Maxio subscription.</summary>
public class MaxioCreateSubscriptionRequest
{
    public long CustomerId { get; set; }
    public string ProductHandle { get; set; } = string.Empty;

    /// <summary>Optional application-side reference stored on the subscription.</summary>
    public string? Reference { get; set; }

    /// <summary>
    /// Maxio duplicate-prevention token. Two submissions with the same token
    /// within 60 minutes result in a 409 instead of a second subscription.
    /// </summary>
    public string? UniquenessToken { get; set; }

    /// <summary>
    /// Payment collection method for the new subscription
    /// (automatic, remittance, invoice, prepaid). When null, Maxio applies
    /// the site/product default, which for automatic-collection sites requires
    /// a payment method on file.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }
}

/// <summary>Result of the idempotent subscribe operation.</summary>
public class MaxioSubscriptionResult
{
    public MaxioSubscriptionResult(MaxioSubscription subscription, bool wasNewlyCreated, MaxioCustomer customer)
    {
        Subscription = subscription;
        WasNewlyCreated = wasNewlyCreated;
        Customer = customer;
    }

    public MaxioSubscription Subscription { get; }
    public MaxioCustomer Customer { get; }

    /// <summary>False when an existing (already-active) subscription was returned instead of creating a new one.</summary>
    public bool WasNewlyCreated { get; }
}