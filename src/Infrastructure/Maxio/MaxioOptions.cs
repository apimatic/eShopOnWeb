using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing configuration, bound from the "Maxio" configuration section.
/// No site, catalog, or credential values are hard-coded; the only derived value is the
/// regional API host, which can always be overridden with <see cref="BaseUrl"/>.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    [Required]
    public string ApiKey { get; set; } = string.Empty;

    [Required]
    public string Subdomain { get; set; } = string.Empty;

    [Required]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional absolute API base address. When set it is used as-is (apart from a
    /// trailing slash needed for relative request paths) instead of deriving a host.
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri ResolveBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var configured = BaseUrl.Trim();
            if (!Uri.TryCreate(configured, UriKind.Absolute, out var configuredUri) ||
                (configuredUri.Scheme != Uri.UriSchemeHttps && configuredUri.Scheme != Uri.UriSchemeHttp))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) URL.");
            }

            return configuredUri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
                ? configuredUri
                : new Uri(configuredUri.AbsoluteUri + "/");
        }

        // Advanced Billing uses {site}.chargify.com in the US and
        // {site}.ebilling.maxio.com in the EU. BaseUrl overrides both.
        var environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        var host = string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";

        return new Uri($"https://{Subdomain.Trim()}.{host}/");
    }
}