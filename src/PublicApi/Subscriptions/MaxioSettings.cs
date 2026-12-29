namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio" configuration section. Nothing here has a default: every value comes from
/// configuration (user-secrets in development, deployment configuration elsewhere).
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (Basic-auth username).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans are offered.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address; when set it is used verbatim instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }
}
