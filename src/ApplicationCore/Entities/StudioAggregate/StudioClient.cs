using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity (the user name in the JWT) to its Mindbody client.
/// The primary key doubles as the claim that makes client creation happen once per identity.
/// </summary>
public class StudioClient
{
    public const string PENDING = "Pending";
    public const string READY = "Ready";

    public string UserName { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public DateTime CreatedUtc { get; set; }
}
