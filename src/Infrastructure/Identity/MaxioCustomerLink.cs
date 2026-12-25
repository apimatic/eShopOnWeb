using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerLink
{
    public string UserId { get; set; } = null!;
    public int? CustomerId { get; set; }
    public string CustomerReference { get; set; } = null!;
    public DateTimeOffset CreatedAtUtc { get; set; }
}
