namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Claim made before a subscribe call is sent to Maxio; the primary key
/// ("user|plan handle") refuses a second concurrent request.
/// </summary>
public class SubscribeClaim
{
    public string Id { get; set; } = string.Empty;
    public System.DateTime ClaimedAtUtc { get; set; }
}
