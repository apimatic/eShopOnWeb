using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    // OpenAPI x-server-configuration: US default. Use BaseUrl for other regions/proxies.
    public Uri? GetBaseAddress()
    {
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
                return null;
            address = $"https://{Subdomain}.chargify.com";
        }

        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri : null;
    }
}
