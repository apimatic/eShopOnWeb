using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerMapping
{
    public string UserId { get; set; } = string.Empty;
    public int? CustomerId { get; set; }
    public string Status { get; set; } = "Reserved";
    public DateTimeOffset UpdatedAt { get; set; }
}
