using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Durable claim and link between an eShop identity and its Maxio customer.
/// A null MaxioCustomerId means a create is in progress or its outcome is unknown.
/// </summary>
public sealed class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;

    public int? MaxioCustomerId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
