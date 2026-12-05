using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity to its Mindbody client. The primary key is the claim that makes sure
/// a client is created only once per identity.
/// </summary>
public class StudioClient
{
    public const string PendingState = "Pending";
    public const string ActiveState = "Active";

    /// <summary>Normalised (upper-invariant) eShop user name.</summary>
    public string ClientKey { get; set; } = string.Empty;
    public string State { get; set; } = PendingState;
    public string? MindbodyClientId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
