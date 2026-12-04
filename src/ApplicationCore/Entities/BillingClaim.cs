using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The primary key (<see cref="Key"/>)
/// is what refuses a second caller; the outcome is recorded on the claim once known.
/// </summary>
public class BillingClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public long? ResultId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
