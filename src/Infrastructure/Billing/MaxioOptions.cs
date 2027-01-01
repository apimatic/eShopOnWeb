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
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && (address.Scheme == Uri.UriSchemeHttps || (address.IsLoopback && address.Scheme == Uri.UriSchemeHttp))
                && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
            {
                return address;
            }

            return null;
        }

        return Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z")
            ? new Uri($"https://{Subdomain}.chargify.com/")
            : null;
    }
}
