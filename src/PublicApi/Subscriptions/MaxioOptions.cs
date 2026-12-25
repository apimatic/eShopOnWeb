using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; init; }
    public string? Subdomain { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? BaseUrl { get; init; }

    public Uri? GetBaseAddress()
    {
        var address = BaseUrl;
        if (string.IsNullOrEmpty(address))
        {
            if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z"))
                return null;

            address = $"https://{Subdomain}.chargify.com/";
        }

        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri : null;
    }
}
