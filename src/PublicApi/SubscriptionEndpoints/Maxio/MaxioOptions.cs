using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

internal sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress(string? region)
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw MaxioException.Configuration();

        if (!string.IsNullOrEmpty(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) &&
                address.Scheme is "https" or "http" && string.IsNullOrEmpty(address.UserInfo) &&
                string.IsNullOrEmpty(address.Query) && string.IsNullOrEmpty(address.Fragment))
                return address;

            throw MaxioException.Configuration();
        }

        if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
            throw MaxioException.Configuration();

        // Region is the server environment in the spec, not the site's sandbox/live mode.
        var domain = region?.Trim().ToUpperInvariant() switch
        {
            "EU" => "ebilling.maxio.com",
            null or "" or "US" => "chargify.com",
            _ => throw MaxioException.Configuration()
        };
        return new Uri($"https://{Subdomain}.{domain}/");
    }
}
