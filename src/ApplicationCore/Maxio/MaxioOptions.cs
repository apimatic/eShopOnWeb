using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section. No values are hard-coded so the same build can run
/// against a different Maxio site and catalog.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section these options bind from.</summary>
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key. Sent as the HTTP Basic username (the password is always "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The Maxio site subdomain, used to derive the API base URL unless <see cref="BaseUrl"/> is set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscription plans (e.g. the container for
    /// the demo catalog). Referenced as "handle:&lt;ProductFamilyHandle&gt;" in the Maxio API.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address override. When set, it is used verbatim instead of deriving
    /// a base URL from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio hosting environment ("US" or "EU"), used only when deriving the base URL from the
    /// subdomain. Defaults to "US" per the Maxio OpenAPI specification's default environment.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Resolves the Maxio API base address. <see cref="BaseUrl"/> wins when set; otherwise the
    /// URL is derived from <see cref="Subdomain"/> using the server templates published in the
    /// Maxio OpenAPI specification (US: https://{site}.chargify.com, EU: https://{site}.ebilling.maxio.com).
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new MaxioConfigurationException(
                $"Maxio:{nameof(Subdomain)} (or {nameof(BaseUrl)}) must be configured.");
        }

        var host = string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";

        return $"https://{Subdomain}.{host}";
    }
}