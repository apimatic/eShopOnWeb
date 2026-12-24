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
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            // Allow local HTTP test servers, but never send credentials over remote HTTP.
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
                && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
                ? uri : null;
        }

        return Subdomain != null && Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z")
            ? new Uri($"https://{Subdomain}.chargify.com/") : null;
    }
}
