using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// Links an eShop identity to its Mindbody client. The primary key (the eShop user id) is the claim
/// that keeps a studio client from being created twice for the same shopper.
/// </summary>
public class StudioClientLink
{
    public const string PendingState = "Pending";
    public const string LinkedState = "Linked";

    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = PendingState;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
