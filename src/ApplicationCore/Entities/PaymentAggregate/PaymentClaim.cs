using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentClaim
{
    [Key]
    public string Key { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public string Status { get; set; } = "Pending";
    public string? PayPalRequestId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
