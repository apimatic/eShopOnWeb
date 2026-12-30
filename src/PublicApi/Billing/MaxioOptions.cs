using System;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw MaxioException.Configuration();
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && (address.Scheme is "https" or "http")
                && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
            {
                return address;
            }

            throw MaxioException.Configuration();
        }

        if (Subdomain.Length is 0 or > 63 || !char.IsAsciiLetterOrDigit(Subdomain[0])
            || !char.IsAsciiLetterOrDigit(Subdomain[^1])
            || Subdomain.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
        {
            throw MaxioException.Configuration();
        }

        return new Uri($"https://{Subdomain}.chargify.com");
    }
}
