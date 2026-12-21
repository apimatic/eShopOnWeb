namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration, bound from the <c>Maxio</c>
/// configuration section. Values come from .NET user-secrets (development) or environment
/// variables / secret stores (deployment) — never from files in the repository.
/// </summary>
public class MaxioSettings
{
    /// <summary>Maxio Chargify API key (sent as the HTTP Basic username).</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain. Used to derive the API base URL
    /// (<c>https://{Subdomain}.chargify.com</c>) when <see cref="BaseUrl"/> is not set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family whose plans this app offers. Handles are stable on a
    /// Maxio site; numeric IDs are not.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional verbatim API base URL override. When set, it is used as-is instead of
    /// deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }
}