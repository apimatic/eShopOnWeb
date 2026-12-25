using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public Uri CreateBaseAddress()
    {
        var configuredAddress = string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain}.chargify.com/"
            : BaseUrl;

        if (!Uri.TryCreate(configuredAddress, UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL.");
        }

        var normalizedAddress = configuredAddress!.EndsWith("/", StringComparison.Ordinal)
            ? configuredAddress
            : configuredAddress + "/";

        return new Uri(normalizedAddress, UriKind.Absolute);
    }
}
