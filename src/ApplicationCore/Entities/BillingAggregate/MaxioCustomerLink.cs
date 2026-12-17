using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public MaxioClaimStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
