namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration, bound from the "Maxio"
/// configuration section. Never hard-code credential values here; supply them through
/// user-secrets (Development), environment variables (Maxio__*), or a secret manager.
/// </summary>
public class MaxioSettings
{
    /// <summary>Name of the configuration section this settings class binds from.</summary>
    public const string ConfigSectionName = "Maxio";

    /// <summary>Maxio API key (sent as the Basic-auth user name; password is "x"). Bound from Maxio:ApiKey.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain used to derive the API base address. Bound from Maxio:Subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscribable plans.
    /// Bound from Maxio:ProductFamilyHandle.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override: when set, used verbatim as the Maxio API base address instead of
    /// deriving https://{Subdomain}.chargify.com. Bound from Maxio:BaseUrl.
    /// </summary>
    public string? BaseUrl { get; set; }
}