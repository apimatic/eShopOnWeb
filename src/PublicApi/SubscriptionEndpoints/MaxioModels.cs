using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MaxioProductEnvelope
{
    public MaxioProduct? Product { get; set; }
}

public class MaxioProduct
{
    public int Id { get; set; }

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

    public DateTimeOffset? ArchivedAt { get; set; }

    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    public int? DefaultProductPricePointId { get; set; }

    public int? ProductPricePointId { get; set; }

    public string? ProductPricePointHandle { get; set; }

    public string? ProductPricePointName { get; set; }
}

public class MaxioCustomerEnvelope
{
    public MaxioCustomer? Customer { get; set; }
}

public class MaxioCustomer
{
    public int Id { get; set; }

    public string? FirstName { get; set; }

    public string? LastName { get; set; }

    public string? Email { get; set; }

    public string? Reference { get; set; }

    public string? Organization { get; set; }
}

public class MaxioCreateCustomerRequest
{
    public MaxioCustomerInput Customer { get; set; } = new();
}

public class MaxioCustomerInput
{
    public string FirstName { get; set; } = string.Empty;

    public string LastName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public string? Reference { get; set; }

    public string? Organization { get; set; }
}

public class MaxioSubscriptionEnvelope
{
    public MaxioSubscription? Subscription { get; set; }
}

public class MaxioCreateSubscriptionRequest
{
    public MaxioCreateSubscriptionInput Subscription { get; set; } = new();
}

public class MaxioCreateSubscriptionInput
{
    public int CustomerId { get; set; }

    public string ProductHandle { get; set; } = string.Empty;

    public string? Reference { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProductPricePointHandle { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaymentCollectionMethod { get; set; }
}

public class MaxioSubscription
{
    public int Id { get; set; }

    public string? State { get; set; }

    public string? Reference { get; set; }

    public long? ProductPriceInCents { get; set; }

    public int? ProductPricePointId { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public string? PaymentCollectionMethod { get; set; }

    public string? Currency { get; set; }

    public MaxioCustomer? Customer { get; set; }

    public MaxioProduct? Product { get; set; }
}
