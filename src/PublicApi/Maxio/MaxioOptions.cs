namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section (e.g. .NET user-secrets).
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio site API key. Sent as the Basic Auth username (password is the literal "x").
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (e.g. "cp-exp-1"). Used to derive the API base URL
    /// when <see cref="BaseUrl"/> is not set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the Maxio product family that contains the subscription plans
    /// exposed by this app.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set, it is used verbatim
    /// instead of deriving a URL from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the Maxio API base address.
    /// </summary>
    /// <exception cref="MaxioConfigurationException">Thrown when the required settings are missing.</exception>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl!;
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            // US-region Maxio sites are served from the {subdomain}.chargify.com host.
            return $"https://{Subdomain}.chargify.com/";
        }

        throw new MaxioConfigurationException(
            $"Maxio is not configured: set '{SectionName}:BaseUrl' or '{SectionName}:Subdomain'.");
    }

    /// <summary>
    /// Validates the settings required to talk to Maxio and authorizes API calls.
    /// </summary>
    /// <exception cref="MaxioConfigurationException">Thrown when a required setting is missing.</exception>
    public void EnsureConfigured()
    {
        ResolveBaseUrl();

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new MaxioConfigurationException(
                $"Maxio is not configured: '{SectionName}:ApiKey' is missing.");
        }
    }

    /// <summary>
    /// Validates the settings required to resolve the configured product family.
    /// </summary>
    /// <exception cref="MaxioConfigurationException">Thrown when the product family handle is missing.</exception>
    public string EnsureProductFamilyConfigured()
    {
        EnsureConfigured();

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                $"Maxio is not configured: '{SectionName}:ProductFamilyHandle' is missing.");
        }

        return ProductFamilyHandle!;
    }
}