using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentOperationClaim
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = PaymentClaimStatuses.InProgress;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
}

public static class PaymentClaimStatuses
{
    public const string InProgress = "InProgress";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";
}
