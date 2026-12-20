using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// Wire models for the Maxio Advanced Billing JSON API. Property names are mapped by
// JsonNamingPolicy.SnakeCaseLower in MaxioClient; attributes cover the two exceptions.

public sealed class MaxioProductEnvelope
{
    public MaxioProduct Product { get; set; } = new();
}

public sealed class MaxioProduct
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public long? InitialChargeInCents { get; set; }
    public int? TrialInterval { get; set; }
    public bool RequireCreditCard { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public MaxioProductFamily? ProductFamily { get; set; }
}

public sealed class MaxioProductFamily
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class MaxioCustomerEnvelope
{
    public MaxioCustomer Customer { get; set; } = new();
}

public sealed class MaxioCustomer
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public sealed class MaxioSubscriptionEnvelope
{
    public MaxioSubscription Subscription { get; set; } = new();
}

public sealed class MaxioSubscription
{
    public int Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Reference { get; set; }
    public long? ProductPriceInCents { get; set; }

    /// <summary>End of the current billing period — the next scheduled charge.</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>Fallback for the next assessment when the period end is not supplied.</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public MaxioCustomer? Customer { get; set; }
    public MaxioProduct? Product { get; set; }
}
