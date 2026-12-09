using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity (JWT login name) to its Mindbody client. The row is the claim that
/// guarantees the client is created once: its primary key is the owner key.
/// </summary>
public class StudioClientLink
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";

    public string OwnerKey { get; set; } = string.Empty;
    public string State { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int HomeLocationId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Optimistic-concurrency token: regenerate on every update so two writers cannot both win.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();
    public void Touch() => Version = Guid.NewGuid();
}
