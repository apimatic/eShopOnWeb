using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Durable correlation and duplicate-prevention data for one user's enrollment in a Maxio plan.
/// Maxio remains the source of truth for the subscription state and billing dates.
/// </summary>
public class MaxioSubscriptionLink
{
    public string UserId { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public string UniquenessToken { get; set; } = string.Empty;
    public long? MaxioSubscriptionId { get; set; }
    public string? LastKnownState { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
