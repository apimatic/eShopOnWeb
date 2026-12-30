using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var address = BaseUrl;
        if (string.IsNullOrEmpty(address) && Uri.CheckHostName(Subdomain) == UriHostNameType.Dns &&
            !Subdomain!.Contains('.'))
        {
            address = $"https://{Subdomain}.chargify.com";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw MaxioException.Configuration();
        }

        return uri;
    }
}
