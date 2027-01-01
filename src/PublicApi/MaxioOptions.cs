using System;

namespace Microsoft.eShopWeb.PublicApi;

public sealed class MaxioOptions
{
    public const string ConfigurationSection = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain}.chargify.com/"
            : BaseUrl;

        return new Uri(address, UriKind.Absolute);
    }
}
