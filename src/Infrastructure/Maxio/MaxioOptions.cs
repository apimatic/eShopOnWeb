using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && (address.Scheme == Uri.UriSchemeHttps || (address.IsLoopback && address.Scheme == Uri.UriSchemeHttp))
                && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0
                ? address : null;
        }

        return Subdomain is not null && Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,62}\z")
            ? new Uri($"https://{Subdomain}.chargify.com/") : null;
    }
}
