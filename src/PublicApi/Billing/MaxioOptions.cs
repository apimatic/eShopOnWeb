using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri? GetBaseAddress()
    {
        if (BaseUrl is not null)
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
                && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
            {
                return address;
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(Subdomain)
            || Subdomain.Length > 63
            || !char.IsAsciiLetterOrDigit(Subdomain[0])
            || !char.IsAsciiLetterOrDigit(Subdomain[^1]))
        {
            return null;
        }

        foreach (var character in Subdomain)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character != '-')
            {
                return null;
            }
        }

        return new Uri($"https://{Subdomain}.chargify.com");
    }
}
