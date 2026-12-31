namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// The "Maxio" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site, as in https://{Subdomain}.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>The product family whose products are the plans this shop offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, it is the API base address and <see cref="Subdomain"/> is not used.</summary>
    public string? BaseUrl { get; set; }
}
