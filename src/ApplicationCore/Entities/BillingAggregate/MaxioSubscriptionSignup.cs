using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public class MaxioSubscriptionSignup
{
    public string UserId { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public string? State { get; set; }
    public long? PriceInCents { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public MaxioClaimStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
