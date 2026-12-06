using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop shopper (JWT user name, lower-cased) to their Mindbody client.
/// The row is the claim that stops two concurrent first bookings from creating two clients.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";

    public string Username { get; set; } = string.Empty;
    public string State { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
}
