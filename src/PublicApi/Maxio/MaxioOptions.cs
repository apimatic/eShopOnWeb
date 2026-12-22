using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration.
/// Bound from the "Maxio" configuration section. No values are hard-coded:
/// ApiKey / Subdomain / ProductFamilyHandle come from environment-provided
/// user secrets (MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN, MAXIO_DEFAULT_PRODUCT_FAMILY).
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key. Used as the Basic-auth username (password is the literal "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (e.g. the sandbox site handle).</summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set, it is used verbatim
    /// instead of a URL derived from <see cref="Subdomain"/> and <see cref="Environment"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio hosting environment: "US" (default) or "EU".
    /// US sites live at https://{subdomain}.chargify.com, EU sites at https://{subdomain}.ebilling.maxio.com.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>Handle of the product family that contains the subscribable plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Resolves the Maxio API base address. An explicit <see cref="BaseUrl"/> wins;
    /// otherwise the URL is derived from <see cref="Subdomain"/> + <see cref="Environment"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the integration is not configured.</exception>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.Trim().TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "The Maxio integration is not configured. Set either Maxio:BaseUrl or Maxio:Subdomain " +
                "(and Maxio:ApiKey) in configuration or user-secrets.");
        }

        var host = string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";

        return $"https://{Subdomain.Trim()}.{host}";
    }
}