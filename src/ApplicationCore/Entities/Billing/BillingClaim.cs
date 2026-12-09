using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// An insert-or-fail claim on one billing write, so identical concurrent requests produce one Maxio write.
/// The primary key is the claim key.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Result { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
