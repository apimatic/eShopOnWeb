using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity (JWT name) to its Mindbody client. The primary key is the claim that
/// stops a second concurrent "create the client" from reaching Mindbody.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";

    public string Identity { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string State { get; set; } = Creating;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
