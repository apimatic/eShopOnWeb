using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;

    public string CustomerReference { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
}
