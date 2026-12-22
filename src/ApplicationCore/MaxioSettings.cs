using System;

namespace Microsoft.eShopWeb;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration, bound from the "Maxio" configuration section.
/// Values are environment/site specific and are supplied through user secrets or environment
/// configuration - never hard-coded here.
/// </summary>
public class MaxioSettings
{
    public const string ConfigSectionName = "Maxio";

    /// <summary>Maxio site API key, used as the user name for HTTP Basic authentication.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (e.g. the sandbox site subdomain).</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the Maxio product family that contains the subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set, it is used verbatim instead of
    /// deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey) &&
        (!string.IsNullOrWhiteSpace(Subdomain) || !string.IsNullOrWhiteSpace(BaseUrl));

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> verbatim when set, otherwise
    /// derived from <see cref="Subdomain"/>.
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl!.TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"{ConfigSectionName}:Subdomain (or {ConfigSectionName}:BaseUrl) must be configured to call the Maxio API.");
        }

        return $"https://{Subdomain}.chargify.com";
    }
}