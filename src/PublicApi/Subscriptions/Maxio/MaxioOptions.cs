using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration, bound from the "Maxio" configuration section.
/// Values must come from user-secrets / environment — never from files committed to the repository.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio Advanced Billing API key (env: MAXIO_API_KEY, secret: Maxio:ApiKey).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain used to derive the API host (env: MAXIO_SITE_SUBDOMAIN, secret: Maxio:Subdomain).</summary>
    public string? Subdomain { get; set; }

    /// <summary>Product family handle whose products are offered as subscription plans (env: MAXIO_DEFAULT_PRODUCT_FAMILY, secret: Maxio:ProductFamilyHandle).</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override used verbatim as the API base address instead of deriving one from the subdomain (secret: Maxio:BaseUrl).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> when set, otherwise https://{Subdomain}.chargify.com.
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
                $"Maxio integration is not configured: set '{SectionName}:BaseUrl' or '{SectionName}:Subdomain'.");
        }

        return $"https://{Subdomain}.chargify.com";
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: set '{SectionName}:ApiKey' (environment variable MAXIO_API_KEY).");
        }

        // Throws when neither BaseUrl nor Subdomain is set.
        _ = ResolveBaseUrl();
    }
}