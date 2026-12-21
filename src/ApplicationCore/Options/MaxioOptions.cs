using System;

namespace Microsoft.eShopWeb.ApplicationCore.Options;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section:
///   Maxio:ApiKey              - Maxio site API key (username for HTTP Basic auth)
///   Maxio:Subdomain           - Maxio site subdomain, used to derive the API base URL
///   Maxio:ProductFamilyHandle - Product family whose products are offered as subscription plans
///   Maxio:BaseUrl             - Optional override; when set, used verbatim as the API base address
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address: the explicit <see cref="BaseUrl"/> override when set,
    /// otherwise derived from the site subdomain.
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
                $"Maxio integration is not configured: neither '{SectionName}:BaseUrl' nor '{SectionName}:Subdomain' is set.");
        }

        return $"https://{Subdomain.Trim()}.chargify.com";
    }
}