using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links an eShop identity (the JWT name) to its studio client in Mindbody.
/// The primary key is the claim that keeps a client from being created twice.
/// </summary>
public class StudioClient
{
    public const string Pending = "Pending";
    public const string Ready = "Ready";

    public string UserName { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public DateTime ClaimedAtUtc { get; set; }
}
