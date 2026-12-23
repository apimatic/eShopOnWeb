using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new MaxioException(BillingFailure.Unavailable);

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
                && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
                return address;

            throw new MaxioException(BillingFailure.Unavailable);
        }

        if (Subdomain == null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,62}\z"))
            throw new MaxioException(BillingFailure.Unavailable);

        return new Uri($"https://{Subdomain}.chargify.com");
    }
}
