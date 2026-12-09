namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>The studio (Mindbody) client created once for an eShop user.</summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
}
