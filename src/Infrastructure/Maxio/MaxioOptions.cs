using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var url = BaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            if (Uri.CheckHostName(Subdomain) != UriHostNameType.Dns || Subdomain!.Contains('.'))
            {
                throw new MaxioConfigurationException();
            }
            url = $"https://{Subdomain}.chargify.com";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) ||
            (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp) ||
            address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0 ||
            string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new MaxioConfigurationException();
        }

        return address;
    }
}

public sealed class MaxioConfigurationException : Exception { }
