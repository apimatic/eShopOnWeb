using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

public enum BillingClaimStatus
{
    Pending = 0,
    Completed = 1,
    Unknown = 2
}

public class CustomerClaim
{
    public string UserId { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public BillingClaimStatus Status { get; set; } = BillingClaimStatus.Pending;
    public int? MaxioCustomerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
