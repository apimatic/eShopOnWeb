using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

public class MaxioSubscriptionClaim
{
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public MaxioClaimStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
