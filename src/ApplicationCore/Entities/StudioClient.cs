using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Maps an eShop identity (JWT name) to its Mindbody client. The primary key is the claim that stops
/// two concurrent first bookings from both creating the client.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";

    public string Username { get; set; } = string.Empty;
    public string State { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
}
