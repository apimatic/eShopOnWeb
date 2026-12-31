using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. ApiKey is a secret: supply it through user-secrets,
/// environment variables or a vault, never appsettings.
/// </summary>
public class MaxioOptions
{
    public const string SECTION_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>
    /// The site name in https://{site}.chargify.com. Not needed when <see cref="BaseUrl"/> is set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// The product family whose products are offered as subscription plans.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. Replaces the address derived from <see cref="Subdomain"/>, e.g. for an EU-hosted site.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The API root, always ending in a slash so relative paths resolve below it.
    /// </summary>
    public Uri GetBaseAddress() =>
        new(string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain}.chargify.com/"
            : $"{BaseUrl.TrimEnd('/')}/");
}
