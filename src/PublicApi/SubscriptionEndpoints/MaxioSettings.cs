namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the <c>Maxio:</c> configuration section. Supply values through user-secrets,
/// environment variables or your secret store — never hard-code them. The startup validation
/// in Program.cs refuses to boot when a required key is missing or blank.
/// </summary>
public class MaxioSettings
{
    /// <summary>Maxio:ApiKey — the Maxio (Chargify) API key used as the Basic-auth username.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio:Subdomain — the Maxio site subdomain (e.g. the sandbox site). Used to derive the API base URL.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Maxio:ProductFamilyHandle — the handle of the product family whose products are the offerable subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Maxio:BaseUrl — optional override. When set, it is used verbatim as the API base
    /// address instead of deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }
}