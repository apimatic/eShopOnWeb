namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>Maps an eShop identity (user name) to its Mindbody client, created once.</summary>
public class StudioClient
{
    public string Username { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
}
