using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioSubscriptionAttempt
{
    public string UserId { get; set; } = string.Empty;
    public string IdempotencyKeyHash { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public string Status { get; set; } = MaxioBillingClaimStatus.Pending;
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public DateTimeOffset UpdatedAt { get; set; }
}
