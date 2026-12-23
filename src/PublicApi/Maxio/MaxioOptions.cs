using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public static void ApplyEnvironmentDefaults(ConfigurationManager configuration)
    {
        SetDefault("ApiKey", "MAXIO_API_KEY");
        SetDefault("Subdomain", "MAXIO_SITE_SUBDOMAIN");
        SetDefault("ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");

        void SetDefault(string name, string variable)
        {
            var key = $"Maxio:{name}";
            if (string.IsNullOrWhiteSpace(configuration[key]) &&
                !string.IsNullOrWhiteSpace(configuration[variable]))
            {
                configuration[key] = configuration[variable];
            }
        }
    }

    public Uri? GetBaseAddress()
    {
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) || Uri.CheckHostName(Subdomain) != UriHostNameType.Dns ||
                Subdomain.Contains('.'))
            {
                return null;
            }

            address = $"https://{Subdomain}.chargify.com";
        }

        return Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
            string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            ? uri
            : null;
    }
}
