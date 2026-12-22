namespace Microsoft.eShopWeb;

/// <summary>
/// Settings for the Maxio Advanced Billing integration, bound from the "Maxio" configuration section.
/// Keys: Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle, Maxio:BaseUrl (optional verbatim
/// base-address override). Values are never hard-coded; they come from configuration (user-secrets in
/// development, environment variables or a secret store in deployment).
/// </summary>
public class MaxioSettings
{
    /// <summary>The Maxio (Chargify) API key — the Basic-auth username. Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The Maxio site subdomain used to derive the API base URL. Required unless BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>The handle of the product family whose products are the offered subscription plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: when set, used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }
}