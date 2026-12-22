using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section (user-secrets in development, environment variables elsewhere).
/// No values are hard-coded so the same build can target any Maxio site and catalog.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (sent as the username of HTTP Basic authentication).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain, e.g. the value behind https://{subdomain}.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override: when set, used verbatim as the API base address instead of
    /// deriving one from <see cref="Subdomain"/> (e.g. for EU-hosted sites or the API Gateway).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address. Prefers <see cref="BaseUrl"/>; otherwise derives the
    /// US-environment Billing API address from the subdomain.
    /// </summary>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return new Uri(BaseUrl);
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio configuration is incomplete: set '{SectionName}:Subdomain' or '{SectionName}:BaseUrl'.");
        }

        return new Uri($"https://{Subdomain}.chargify.com");
    }
}