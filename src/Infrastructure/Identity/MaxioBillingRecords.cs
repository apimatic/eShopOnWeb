using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public enum MaxioClaimState
{
    Pending = 0,
    Completed = 1,
    Unknown = 2
}

public sealed class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;
    public int? CustomerId { get; set; }
    public MaxioClaimState State { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class MaxioSubscriptionClaim
{
    public string UserId { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public MaxioClaimState State { get; set; }
    public int? CustomerId { get; set; }
    public int? SubscriptionId { get; set; }
    public string? ProviderState { get; set; }
    public long? PriceInCents { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
