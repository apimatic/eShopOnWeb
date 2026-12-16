using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentOperationClaim
{
    public string Id { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public string Status { get; set; } = "Pending";
    public string? ResultReference { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
}
