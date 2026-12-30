using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerMapping
{
    public string UserId { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public string State { get; set; } = BillingClaimStates.Pending;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
