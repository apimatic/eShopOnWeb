using System.Linq;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the page cap was hit and more plans may exist.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string PlanHandle { get; set; } = "";
    public string PlanName { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = "";
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
}

public class SubscriptionListDto
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

/// <summary>Body of POST api/subscriptions and POST api/subscriptions/{id}/switch.</summary>
public class PlanSelectionRequest
{
    public string? PlanHandle { get; set; }
    // Accepted aliases for the same value.
    public string? ProductHandle { get; set; }
    public string? NewPlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }

    public string? Resolve() =>
        new[] { PlanHandle, NewPlanHandle, ProductHandle, Handle, Plan }
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();
}

/// <summary>A failure already translated to a caller-safe HTTP status and message.</summary>
public class SubscriptionFailure : Exception
{
    public int Status { get; }
    public int? ProviderStatus { get; }
    public SubscriptionFailure(int status, string message, int? providerStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        ProviderStatus = providerStatus;
    }
}

/// <summary>A write whose outcome is unknown (connection dropped / unreadable 2xx).</summary>
internal class AmbiguousWriteException : Exception
{
    public AmbiguousWriteException(Exception inner) : base("Write outcome unknown.", inner) { }
}
