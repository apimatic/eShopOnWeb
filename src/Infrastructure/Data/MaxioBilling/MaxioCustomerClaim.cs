using System;

namespace Microsoft.eShopWeb.Infrastructure.Data.MaxioBilling;

public sealed class MaxioCustomerClaim
{
    public string UserId { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public string State { get; set; } = MaxioBillingClaimState.Pending;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
