namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. ApiKey is a secret: supply it through user-secrets, environment
/// variables or a key vault, never through a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>
    /// The site name in https://{subdomain}.chargify.com. Not needed when <see cref="BaseUrl"/> is set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// API handle of the product family whose products are offered as plans.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used instead of the one derived from <see cref="Subdomain"/>. Needed for sites
    /// outside the US environment, whose host differs.
    /// </summary>
    public string? BaseUrl { get; set; }
}
