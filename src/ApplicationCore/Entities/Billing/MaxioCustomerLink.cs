using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

public class MaxioCustomerLink
{
    public required string UserId { get; set; }
    public required string CustomerReference { get; set; }
    public int? MaxioCustomerId { get; set; }
    public MaxioProvisioningState State { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
