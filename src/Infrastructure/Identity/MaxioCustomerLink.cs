using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public string Reference { get; set; } = string.Empty;

    public string State { get; set; } = "Reserved";

    public DateTimeOffset LeaseExpiresAt { get; set; }

    public int Version { get; set; }
}
