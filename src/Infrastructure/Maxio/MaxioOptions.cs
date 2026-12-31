using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
                ? uri : null;
        }

        if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Contains('.') ||
            Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
        {
            return null;
        }

        // x-server-configuration in maxio-spec/maxio/openapi.yaml.
        var domain = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT") == "EU"
            ? "ebilling.maxio.com" : "chargify.com";
        return new Uri($"https://{Subdomain}.{domain}");
    }
}
