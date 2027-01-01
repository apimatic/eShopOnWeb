using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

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
            if (string.IsNullOrWhiteSpace(Subdomain) || Uri.CheckHostName(Subdomain) != UriHostNameType.Dns ||
                Subdomain.Contains('.'))
            {
                return null;
            }

            address = $"https://{Subdomain}.chargify.com";
        }

        return Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }
}
