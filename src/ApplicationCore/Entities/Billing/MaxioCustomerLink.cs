using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// Links a shop buyer (the JWT name) to their Maxio customer. The primary key is the claim that
/// stops two concurrent first subscriptions from creating two Maxio customers.
/// </summary>
public class MaxioCustomerLink
{
    public string BuyerId { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public DateTime ClaimedAtUtc { get; set; } = DateTime.UtcNow;
}
