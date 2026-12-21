using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string? PricePointName { get; set; }
}

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string? PlanName { get; set; }
    public string? State { get; set; }
    public bool IsActive { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public string? Reference { get; set; }
}

public sealed record SubscriptionUser(string Id, string Email, string UserName);

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string handle)
        : base($"Subscription plan '{handle}' was not found in the configured Maxio product family.")
    {
    }
}

public sealed class SubscriptionRequestException : Exception
{
    public SubscriptionRequestException(string message) : base(message)
    {
    }
}
