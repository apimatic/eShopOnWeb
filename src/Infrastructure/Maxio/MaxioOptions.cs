using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                && uri.Scheme is "https" or "http" && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "")
            {
                return uri;
            }
            return null;
        }

        return Uri.CheckHostName(Subdomain) == UriHostNameType.Dns && !Subdomain!.Contains('.')
            ? new Uri($"https://{Subdomain}.chargify.com")
            : null;
    }
}
