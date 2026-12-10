using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a billing write. The primary key is refused by the store for a second concurrent
/// claimant, so two requests for the same write never both reach the billing provider.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public Guid ClaimId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
