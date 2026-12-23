using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings for Maxio Advanced Billing, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address. When set it is used as is and <see cref="Subdomain"/> is ignored,
    /// e.g. for EU-hosted sites, which do not live on chargify.com.
    /// </summary>
    public string? BaseUrl { get; set; }

    internal string GetBaseAddress() => string.IsNullOrWhiteSpace(BaseUrl)
        ? $"https://{Subdomain}.chargify.com"
        : BaseUrl.TrimEnd('/');
}
