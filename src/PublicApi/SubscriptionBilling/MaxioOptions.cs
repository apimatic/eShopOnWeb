namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Maxio Advanced Billing settings bound from the "Maxio" configuration section.
/// Values come from configuration (user-secrets / environment variables — Maxio:ApiKey,
/// Maxio:Subdomain, Maxio:ProductFamilyHandle, optional Maxio:BaseUrl); no value is ever
/// hard-coded here so the same build runs against a different Maxio site and catalog.
/// </summary>
public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio Chargify API key (the HTTP Basic username). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain used to derive the API host. Required unless BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Product family handle containing the subscription plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional verbatim override of the API base address. When set it is used as-is instead of
    /// deriving the address from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }
}