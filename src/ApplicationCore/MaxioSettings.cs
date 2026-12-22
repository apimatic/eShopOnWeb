namespace Microsoft.eShopWeb;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration.
/// Bound from the "Maxio" configuration section. No values are hard-coded;
/// populate via user-secrets or environment-specific configuration.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (used as the Basic auth username; password is the literal "X").</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (e.g. the sandbox subdomain).</summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set, it is used verbatim
    /// instead of deriving https://{Subdomain}.chargify.com.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Handle of the product family that contains the subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Resolves the base address for Billing API calls: <see cref="BaseUrl"/> when set,
    /// otherwise derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl;
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            return $"https://{Subdomain}.chargify.com";
        }

        return null;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey) && ResolveBaseUrl() != null;
}