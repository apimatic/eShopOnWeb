using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw MaxioException.Unavailable("Configure Maxio:ApiKey and Maxio:ProductFamilyHandle.");
        }

        if (BaseUrl is not null)
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && address.Scheme is "https" or "http"
                && address.UserInfo.Length == 0
                && address.Query.Length == 0
                && address.Fragment.Length == 0)
            {
                return address;
            }

            throw MaxioException.Unavailable("Configure Maxio:BaseUrl as an absolute HTTP or HTTPS base address.");
        }

        if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
        {
            throw MaxioException.Unavailable("Configure Maxio:Subdomain as a DNS label.");
        }

        return new Uri($"https://{Subdomain}.chargify.com/");
    }
}
