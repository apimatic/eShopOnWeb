using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// Claim for the studio client of one eShop identity. The primary key (the shopper's user name) is what
/// refuses a second concurrent "create the client" for the same shopper.
/// </summary>
public class StudioClientClaim
{
    public const string CREATING = "Creating";
    public const string CREATED = "Created";

    public string ShopperId { get; set; } = string.Empty;
    public string State { get; set; } = CREATING;
    /// <summary>Mindbody client id, set once the client exists.</summary>
    public string? MindbodyClientId { get; set; }
    /// <summary>The caller-chosen client id sent to AddClient (our reference for reconciliation).</summary>
    public string NewId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public DateTime ClaimedUtc { get; set; }
}
