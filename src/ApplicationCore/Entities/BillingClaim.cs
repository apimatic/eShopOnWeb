using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An insert-or-fail claim on one billing intent (e.g. "this shopper subscribes to this plan").
/// The primary key is the claim key, so a second identical request is refused by the store.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    /// <summary>Reference sent to Maxio with the write (lets the write be found again).</summary>
    public string Reference { get; set; } = string.Empty;
    /// <summary>Set once the first request has recorded its result (e.g. the Maxio subscription id).</summary>
    public string? Result { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
