using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Durable link between an eShop user and the Maxio customer created for that user.
/// A row is claimed before the provider create call and remains Pending until reconciled.
/// </summary>
public sealed class MaxioCustomerMapping
{
    public string UserId { get; set; } = string.Empty;

    public string CustomerReference { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public string Status { get; set; } = "Pending";

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset UpdatedAtUtc { get; set; }
}
