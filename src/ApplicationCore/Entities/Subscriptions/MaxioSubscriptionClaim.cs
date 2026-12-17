using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

public class MaxioSubscriptionClaim
{
    public string Reference { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public string UserIdentity { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public ClaimState State { get; set; }
    public string? LastKnownState { get; set; }
    public long? PriceInCents { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
