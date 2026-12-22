using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration, bound from the "Maxio"
/// configuration section. Values are supplied through environment variables or .NET
/// user-secrets and are never stored in source control. Expected keys:
/// <list type="bullet">
///   <item><term>Maxio:ApiKey</term><description>Maxio API key (environment variable: MAXIO_API_KEY).</description></item>
///   <item><term>Maxio:Subdomain</term><description>Maxio site subdomain, e.g. "cp-exp-4" (environment variable: MAXIO_SITE_SUBDOMAIN).</description></item>
///   <item><term>Maxio:ProductFamilyHandle</term><description>Handle of the product family that contains the subscription plans (environment variable: MAXIO_DEFAULT_PRODUCT_FAMILY).</description></item>
///   <item><term>Maxio:BaseUrl</term><description>Optional override. When set, it is used verbatim as the API base address instead of deriving https://{Subdomain}.chargify.com.</description></item>
/// </list>
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key, used as the username for HTTP Basic authentication.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (e.g. "cp-exp-4").</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family that holds the subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional absolute API base address override.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> when set, otherwise
    /// https://{Subdomain}.chargify.com (the Maxio US production environment).
    /// </summary>
    /// <exception cref="MaxioConfigurationException">Thrown when neither BaseUrl nor Subdomain is configured, or BaseUrl is invalid.</exception>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return uri;
            }

            throw new MaxioConfigurationException(
                $"Maxio:BaseUrl '{BaseUrl}' is not a valid absolute http(s) address.");
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            return new Uri($"https://{Subdomain.Trim()}.chargify.com");
        }

        throw new MaxioConfigurationException(
            "Maxio billing is not configured: set Maxio:Subdomain (environment variable MAXIO_SITE_SUBDOMAIN) " +
            "or Maxio:BaseUrl.");
    }

    /// <summary>
    /// Throws a <see cref="MaxioConfigurationException"/> when the settings required for any
    /// Maxio API call (API key and base address) are missing.
    /// </summary>
    public void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new MaxioConfigurationException(
                "Maxio:ApiKey is not configured. Provide it through the MAXIO_API_KEY environment variable or " +
                "'dotnet user-secrets set \"Maxio:ApiKey\" <value> --project src/PublicApi'.");
        }

        // Also validates the base address derivation.
        ResolveBaseUrl();
    }

    /// <summary>
    /// Returns the configured product family handle, or throws a
    /// <see cref="MaxioConfigurationException"/> when it is missing.
    /// </summary>
    public string EnsureProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                "Maxio:ProductFamilyHandle is not configured. Provide it through the MAXIO_DEFAULT_PRODUCT_FAMILY " +
                "environment variable or 'dotnet user-secrets set \"Maxio:ProductFamilyHandle\" <value> --project src/PublicApi'.");
        }

        return ProductFamilyHandle.Trim();
    }
}