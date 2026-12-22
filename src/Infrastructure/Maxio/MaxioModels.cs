using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// ---------------------------------------------------------------------------
// Response models. Property names follow the Maxio OpenAPI specification
// (maxio-spec/) and are mapped to/from the API's snake_case wire format by
// MaxioJson.Options. Only the fields this integration needs are declared;
// unknown response members are ignored.
// ---------------------------------------------------------------------------

/// <summary>Corresponds to components/schemas/Customer.yaml.</summary>
public class MaxioCustomer
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Organization { get; set; }

    /// <summary>The unique identifier used within the merchant application for this customer.</summary>
    public string? Reference { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>Corresponds to components/schemas/Product-Family.yaml.</summary>
public class MaxioProductFamily
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
}

/// <summary>Corresponds to components/schemas/Product.yaml.</summary>
public class MaxioProduct
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public bool Taxable { get; set; }
    public bool RequireCreditCard { get; set; }

    /// <summary>Legacy product-level price fields; with the catalog experience these may be null.</summary>
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? InitialChargeInCents { get; set; }
    public long? TrialPriceInCents { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }
    public MaxioProductFamily? ProductFamily { get; set; }
}

/// <summary>Corresponds to components/schemas/Product-Price-Point.yaml.</summary>
public class MaxioPricePoint
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public long ProductId { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>Corresponds to components/schemas/Subscription.yaml.</summary>
public class MaxioSubscription
{
    public long Id { get; set; }

    /// <summary>One of the values of components/schemas/Subscription-State.yaml (active, trialing, past_due, canceled, ...).</summary>
    public string? State { get; set; }

    public long BalanceInCents { get; set; }
    public long TotalRevenueInCents { get; set; }

    /// <summary>The recurring amount of the product (and version) currently subscribed, in cents.</summary>
    public long? ProductPriceInCents { get; set; }

    public long? ProductPricePointId { get; set; }
    public string? ProductPricePointType { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>When the next regularly scheduled charge will occur.</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>When capture of payment will be tried or retried; usually tracks CurrentPeriodEndsAt.</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? TrialStartedAt { get; set; }
    public DateTimeOffset? TrialEndedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public MaxioCustomer? Customer { get; set; }
    public MaxioProduct? Product { get; set; }
}

// ---------------------------------------------------------------------------
// Request models. Serialized with the same snake_case policy as the responses.
// ---------------------------------------------------------------------------

/// <summary>
/// The customer payload of a Create Customer request (POST /customers.json,
/// components/schemas/Create-Customer.yaml). first_name, last_name and email are required.
/// </summary>
public class MaxioCustomerInput
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;

    /// <summary>Must be unique per site; used here to make customer creation idempotent.</summary>
    public string? Reference { get; set; }
}

/// <summary>Envelope of POST /customers.json.</summary>
public class MaxioCreateCustomerRequest
{
    public MaxioCustomerInput Customer { get; set; } = new();
}

/// <summary>
/// The subscription payload of a Create Subscription request (POST /subscriptions.json,
/// components/schemas/Create-Subscription.yaml).
/// </summary>
public class MaxioSubscriptionInput
{
    public long? CustomerId { get; set; }
    public string? ProductHandle { get; set; }
    public long? ProductId { get; set; }
    public string? ProductPricePointHandle { get; set; }

    /// <summary>One of the values of components/schemas/Collection-Method.yaml (automatic, remittance, prepaid).</summary>
    public string? PaymentCollectionMethod { get; set; }
}

/// <summary>Envelope of POST /subscriptions.json.</summary>
public class MaxioCreateSubscriptionRequest
{
    public MaxioSubscriptionInput Subscription { get; set; } = new();
}

// ---------------------------------------------------------------------------
// Response envelopes
// ---------------------------------------------------------------------------

internal class MaxioCustomerEnvelope
{
    public MaxioCustomer? Customer { get; set; }
}

internal class MaxioProductEnvelope
{
    public MaxioProduct? Product { get; set; }
}

internal class MaxioPricePointsEnvelope
{
    public List<MaxioPricePoint>? PricePoints { get; set; }
}

internal class MaxioSubscriptionEnvelope
{
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>
/// Shared System.Text.Json configuration for the Maxio wire format: the API uses
/// snake_case member names (e.g. "price_in_cents", "next_assessment_at").
/// </summary>
internal static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}