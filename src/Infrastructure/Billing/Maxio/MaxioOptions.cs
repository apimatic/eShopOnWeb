using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional API base address, used as-is instead of the one derived from <see cref="Subdomain"/>.
    /// Needed for sites that are not on the US production server (e.g. EU-hosted ones).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>The API base address, always ending in a slash so that relative paths are appended to it.</summary>
    public Uri GetBaseAddress() => new(string.IsNullOrWhiteSpace(BaseUrl)
        ? $"https://{Subdomain}.chargify.com/"
        : BaseUrl.TrimEnd('/') + "/");
}
