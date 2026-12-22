using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Binds to the "Maxio" configuration section. Values are supplied via .NET user-secrets
/// (local development) or environment variables (containers/CI); none are stored in the repo.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio Advanced Billing API key (env: MAXIO_API_KEY). Used as the Basic-auth username.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Advanced Billing site subdomain, e.g. the part before ".chargify.com" (env: MAXIO_SITE_SUBDOMAIN).</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family that contains the subscribable plans (env: MAXIO_DEFAULT_PRODUCT_FAMILY).</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: when set, used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Maxio hosting region: "US" (default, *.chargify.com) or "EU" (*.ebilling.maxio.com). Env: MAXIO_ENVIRONMENT.</summary>
    public string? Environment { get; set; }

    private const string UsHost = "chargify.com";
    private const string EuHost = "ebilling.maxio.com";

    /// <summary>
    /// Resolves the API base address. An explicit <see cref="BaseUrl"/> wins; otherwise the host is
    /// derived from <see cref="Subdomain"/> and <see cref="Environment"/> per Maxio's documented domains.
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
                $"Maxio is not configured. Set '{SectionName}:Subdomain' (or '{SectionName}:BaseUrl') via user-secrets or the MAXIO_SITE_SUBDOMAIN environment variable.");
        }

        var host = string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase) ? EuHost : UsHost;
        return $"https://{Subdomain}.{host}";
    }

    /// <summary>Returns the API key or throws a configuration exception that explains how to supply it.</summary>
    public string RequireApiKey()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new MaxioConfigurationException(
                $"Maxio is not configured. Set '{SectionName}:ApiKey' via user-secrets or the MAXIO_API_KEY environment variable.");
        }

        return ApiKey;
    }
}