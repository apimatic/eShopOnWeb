using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new MaxioException("configure billing", configurationMissing: true);
        }

        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (Uri.CheckHostName(Subdomain) != UriHostNameType.Dns || Subdomain!.Contains('.'))
            {
                throw new MaxioException("configure billing", configurationMissing: true);
            }

            address = $"https://{Subdomain}.chargify.com/";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new MaxioException("configure billing", configurationMissing: true);
        }

        return uri;
    }
}
