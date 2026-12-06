using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken in this application's own store BEFORE a billing write is sent to Maxio.
/// The composite primary key (OwnerKey, Kind, TargetKey) is what refuses the second claimant.
/// Kind "sub": a shopper (OwnerKey = customer reference) holds a subscription to a plan (TargetKey = plan handle).
/// Kind "plan": a plan name (TargetKey) is being / has been created in a brand (OwnerKey = brand id).
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    public string OwnerKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string ClaimId { get; set; } = Guid.NewGuid().ToString("N");
    public int? MaxioId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
