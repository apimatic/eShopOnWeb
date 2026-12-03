namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity. The user name is the primary key, so a
/// second concurrent creation for the same identity is refused by the store.
/// </summary>
public class StudioClient
{
    public const string CREATING = "Creating";
    public const string CREATED = "Created";

    public string UserName { get; set; } = string.Empty;
    /// <summary>The Mindbody client id (the value sent as NewId when creating the client).</summary>
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public string State { get; set; } = CREATING;
    public System.DateTimeOffset CreatedAt { get; set; }
}
