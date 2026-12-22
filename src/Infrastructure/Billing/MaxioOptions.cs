using System;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Configuration for the Maxio (Billing API) integration, bound from the "Maxio"
/// configuration section. No secret values are stored in the repository; populate
/// via user-secrets, environment variables (Maxio__*), or deployment config.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    private static readonly Regex SubdomainPattern = new("^[a-zA-Z0-9-]+$", RegexOptions.Compiled);

    /// <summary>Maxio site API key, used as the HTTP Basic auth username (password is "X").</summary>
    public string? ApiKey { get; set; }

    /// <summary>The Maxio site subdomain; the API base URL is https://{subdomain}.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family that contains the subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set, it is used verbatim
    /// instead of deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the absolute API base address, preferring <see cref="BaseUrl"/>.
    /// </summary>
    /// <exception cref="MaxioConfigurationException">When neither a valid BaseUrl nor Subdomain is configured.</exception>
    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return uri;
            }

            throw new MaxioConfigurationException(
                $"{SectionName}:BaseUrl is not a valid absolute http(s) URL.");
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            var subdomain = Subdomain.Trim();
            if (!SubdomainPattern.IsMatch(subdomain))
            {
                throw new MaxioConfigurationException(
                    $"{SectionName}:Subdomain contains unsupported characters.");
            }

            return new Uri($"https://{subdomain}.chargify.com");
        }

        throw new MaxioConfigurationException(
            $"Maxio subscription billing is not configured: set {SectionName}:Subdomain (or {SectionName}:BaseUrl).");
    }

    /// <summary>
    /// Validates that everything needed to serve subscription-billing requests is configured.
    /// </summary>
    /// <exception cref="MaxioConfigurationException">When any required setting is missing.</exception>
    public void EnsureBillingConfigured()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new MaxioConfigurationException(
                $"{SectionName}:ApiKey is not configured. Provide it via user-secrets or the MAXIO_API_KEY environment variable.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                $"{SectionName}:ProductFamilyHandle is not configured. Provide it via user-secrets or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }

        // Also validates BaseUrl/Subdomain.
        ResolveBaseUri();
    }
}