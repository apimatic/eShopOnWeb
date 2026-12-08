using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived lease on one billing operation, so the same operation cannot run twice at once.
/// The primary key is the claim key; a second insert of the same key is refused by the store.
/// </summary>
public class MaxioOperationClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}
