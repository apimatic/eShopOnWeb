using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration, bound from the "Maxio"
/// configuration section. None of these values are hard-coded; they are supplied via
/// .NET user-secrets (Development) or environment variables.
/// </summary>
public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Site API key (Settings → API Keys in the Maxio app). Bound from Maxio:ApiKey.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain, e.g. "my-site" for https://my-site.chargify.com. Bound from Maxio:Subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products ("plans") are offered. Bound from Maxio:ProductFamilyHandle.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address override. When set, it is used verbatim instead of
    /// deriving https://{Subdomain}.chargify.com. Bound from Maxio:BaseUrl.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address: the BaseUrl override when set, otherwise
    /// https://{Subdomain}.chargify.com (Maxio serves every environment from the
    /// site's own subdomain on chargify.com).
    /// </summary>
    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri))
            {
                throw new InvalidOperationException($"Maxio:{nameof(BaseUrl)} is not a valid absolute URL.");
            }

            // Normalize a trailing slash so relative resource paths (customers.json, ...)
            // are appended to the override instead of replacing its last segment.
            return new Uri(BaseUrl!.TrimEnd('/') + "/");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio billing is not configured: set Maxio:{nameof(Subdomain)} (or Maxio:{nameof(BaseUrl)}).");
        }

        return new Uri($"https://{Subdomain}.chargify.com");
    }
}