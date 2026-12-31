using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (Uri.CheckHostName(Subdomain) != UriHostNameType.Dns || Subdomain.Contains('.'))
                throw new MaxioException(MaxioFailure.Unavailable);

            address = $"https://{Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle)
            || !Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new MaxioException(MaxioFailure.Unavailable);

        return uri;
    }
}
