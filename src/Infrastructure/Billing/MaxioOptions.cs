using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    internal Uri? GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            return null;

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Regex.IsMatch(Subdomain, "^[a-zA-Z0-9-]{1,63}$")
                ? new Uri($"https://{Subdomain}.chargify.com/") : null;
        }

        return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) &&
            uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" ? uri : null;
    }
}
