using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

public class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public MaxioClaimState State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
