using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
                && address.UserInfo == "" && address.Query == "" && address.Fragment == ""
                ? address : null;
        }

        return Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,62}\z")
            ? new Uri($"https://{Subdomain}.chargify.com/") : null;
    }
}
