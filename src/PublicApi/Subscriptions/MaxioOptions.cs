using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public bool TryGetBaseAddress(out Uri? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(ApiKey) || ApiKey.Contains(':') ||
            string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            return false;
        }

        var url = BaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
                return false;

            url = $"https://{Subdomain}.chargify.com";
        }

        return Uri.TryCreate(url, UriKind.Absolute, out address) &&
            (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)) &&
            address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0;
    }
}
