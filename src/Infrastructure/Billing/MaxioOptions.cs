using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new MaxioException(MaxioFailure.Configuration);

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var url) &&
                (url.Scheme == Uri.UriSchemeHttps || (url.IsLoopback && url.Scheme == Uri.UriSchemeHttp)) &&
                url.UserInfo == "" && url.Query == "" && url.Fragment == "")
                return url;

            throw new MaxioException(MaxioFailure.Configuration);
        }

        if (Subdomain == null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z"))
            throw new MaxioException(MaxioFailure.Configuration);

        return new Uri($"https://{Subdomain}.chargify.com");
    }
}
