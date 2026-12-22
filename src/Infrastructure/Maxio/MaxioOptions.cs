using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bindable settings for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section. No credential values are stored in this repository; populate the
/// section from environment variables (MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN,
/// MAXIO_DEFAULT_PRODUCT_FAMILY), e.g. via .NET user-secrets or environment-specific
/// configuration.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (sent as the Basic-auth username; password is "x" per the spec).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Maxio site subdomain, e.g. the sandbox site subdomain.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the Maxio product family that contains the subscribable plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional override for the API base address. When set, it is used verbatim; otherwise the
    /// base address is derived from <see cref="Subdomain"/> using the spec's default (US)
    /// server template: https://{site}.chargify.com
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> verbatim when set, otherwise
    /// derived from <see cref="Subdomain"/> per the OpenAPI spec server templates.
    /// </summary>
    /// <exception cref="MaxioConfigurationException">Thrown when neither BaseUrl nor Subdomain is configured, or BaseUrl is not a valid absolute URI.</exception>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var trimmed = BaseUrl.Trim();
            if (!trimmed.EndsWith("/", StringComparison.Ordinal))
            {
                trimmed += "/";
            }

            try
            {
                return new Uri(trimmed, UriKind.Absolute);
            }
            catch (UriFormatException ex)
            {
                throw new MaxioConfigurationException(
                    $"Maxio:BaseUrl is not a valid absolute URI. Correct the configured value in the \"{MaxioOptions.SectionName}\" configuration section.", ex);
            }
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new MaxioConfigurationException(
                $"Maxio billing is not configured: set Maxio:Subdomain (derived from the MAXIO_SITE_SUBDOMAIN environment variable) or Maxio:BaseUrl in the \"{MaxioOptions.SectionName}\" configuration section.");
        }

        // Spec (maxio-spec/maxio/openapi.yaml, x-server-configuration, US environment / default server):
        //   https://{site}.chargify.com
        return new Uri($"https://{Subdomain.Trim()}.chargify.com/");
    }
}