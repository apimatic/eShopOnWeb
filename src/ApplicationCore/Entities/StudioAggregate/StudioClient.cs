using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity (JWT user name) to its Mindbody client. The row is inserted (state Creating)
/// BEFORE the client is created in Mindbody: the primary key refuses a second concurrent creation.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";

    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
