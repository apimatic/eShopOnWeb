using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// An in-flight claim on a billing write. The primary key (<see cref="Key"/>) is what refuses
/// a second concurrent caller; the row is released once the write is settled.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
