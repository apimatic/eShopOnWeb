using System;

namespace Microsoft.eShopWeb.Infrastructure.Data.MaxioBilling;

public sealed class MaxioSubscriptionClaim
{
    public string UserId { get; set; } = string.Empty;
    public string IdempotencyKeyHash { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public string State { get; set; } = MaxioBillingClaimState.Pending;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
