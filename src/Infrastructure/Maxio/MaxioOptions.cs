using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    internal Uri? GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                && uri.Scheme is "https" or "http" && uri.Query.Length == 0
                && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0 ? uri : null;
        }

        if (Uri.CheckHostName(Subdomain) != UriHostNameType.Dns || Subdomain.Contains('.'))
        {
            return null;
        }

        // Regional hosts and default region from openapi.yaml, info.x-server-configuration.
        var domain = string.Equals(Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT"), "EU",
            StringComparison.OrdinalIgnoreCase) ? "ebilling.maxio.com" : "chargify.com";
        return new Uri($"https://{Subdomain}.{domain}");
    }
}
