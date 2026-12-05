using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write. The primary key (<see cref="Key"/>) is refused by the store when a
/// second caller tries to claim the same write, so a duplicate never reaches the billing provider.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string? Result { get; set; }
}
