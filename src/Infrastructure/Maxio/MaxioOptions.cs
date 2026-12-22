using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section. Values are supplied through user-secrets / environment-specific
/// configuration and are never checked into the repository.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio API key (username for HTTP Basic authentication; the password is always "X").
    /// Bound from <c>Maxio:ApiKey</c> (environment variable <c>MAXIO_API_KEY</c>).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain, e.g. the sandbox site subdomain.
    /// Bound from <c>Maxio:Subdomain</c> (environment variable <c>MAXIO_SITE_SUBDOMAIN</c>).
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscribable plans.
    /// Bound from <c>Maxio:ProductFamilyHandle</c> (environment variable <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c>).
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the Billing API base address. When set, it is used verbatim;
    /// otherwise the base address is derived from <see cref="Subdomain"/> as
    /// <c>https://{Subdomain}.chargify.com</c>. Bound from <c>Maxio:BaseUrl</c>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the Billing API base address, or throws a descriptive configuration error.
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set 'Maxio:Subdomain' (or 'Maxio:BaseUrl') in configuration or user-secrets.");
        }

        return $"https://{Subdomain}.chargify.com";
    }

    /// <summary>
    /// Throws a descriptive configuration error when the API key is missing.
    /// </summary>
    public void EnsureApiKeyConfigured()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set 'Maxio:ApiKey' in configuration or user-secrets.");
        }
    }

    /// <summary>
    /// Throws a descriptive configuration error when the product family handle is missing.
    /// </summary>
    public string EnsureProductFamilyConfigured()
    {
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set 'Maxio:ProductFamilyHandle' in configuration or user-secrets.");
        }

        return ProductFamilyHandle;
    }
}