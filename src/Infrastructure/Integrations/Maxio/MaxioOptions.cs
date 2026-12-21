using System;

namespace Microsoft.eShopWeb.Infrastructure.Integrations.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section. Values are supplied by
/// user-secrets (populated from the MAXIO_* environment variables) or by environment
/// variables using the standard <c>Maxio__Key</c> form. No value is baked into the build.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional. When set, used verbatim instead of deriving a URL from the subdomain.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Resolves the API base address. US sites live on chargify.com; EU sites on
    /// ebilling.maxio.com (see the Maxio "Environments" API reference).
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl;
        }

        var domain = string.Equals(
            Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT"),
            "EU",
            StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";

        return $"https://{Subdomain}.{domain}";
    }
}
