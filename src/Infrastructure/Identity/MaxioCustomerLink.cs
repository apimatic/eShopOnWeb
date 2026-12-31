using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public bool IsComplete { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
