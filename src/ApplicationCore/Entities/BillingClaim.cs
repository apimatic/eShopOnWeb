using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken in the app's own database before a billing write is sent to Maxio.
/// The primary key (<see cref="Key"/>) is what refuses a second concurrent claim.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
