namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// Bound from the <c>Maxio</c> configuration section. No value has a default: the same build runs against
/// whichever Maxio site and catalog the deployment configures.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site's API key (a secret; user-secrets / environment / secret store only).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the site subdomain the API address is derived from.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are the store's plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address instead of the
    /// one derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    internal bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
}
