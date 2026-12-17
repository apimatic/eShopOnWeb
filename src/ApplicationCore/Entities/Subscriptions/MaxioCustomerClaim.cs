using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

public class MaxioCustomerClaim
{
    public string Reference { get; set; } = string.Empty;
    public string UserIdentity { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public ClaimState State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
