using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw MaxioException.Unconfigured();

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) &&
                address.Scheme is "http" or "https" && string.IsNullOrEmpty(address.UserInfo) &&
                string.IsNullOrEmpty(address.Query) && string.IsNullOrEmpty(address.Fragment))
                return address;

            throw MaxioException.Unconfigured();
        }

        if (Subdomain is null || !Regex.IsMatch(Subdomain, "^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\\z"))
            throw MaxioException.Unconfigured();

        return new Uri($"https://{Subdomain}.chargify.com/");
    }
}
