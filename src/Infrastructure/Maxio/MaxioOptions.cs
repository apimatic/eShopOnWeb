using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Subdomain != null && Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z")
                ? new Uri($"https://{Subdomain}.chargify.com/")
                : null;
        }

        // Resolve relative paths beneath the entire override, including a proxy prefix.
        if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme is "https" or "http" && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "")
        {
            return BaseUrl.EndsWith('/') ? uri : new Uri(BaseUrl + "/");
        }

        return null;
    }
}
