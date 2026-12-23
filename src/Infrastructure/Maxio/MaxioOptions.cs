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
            throw new BillingException(BillingError.Unavailable);

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
                uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "")
                return uri;

            throw new BillingException(BillingError.Unavailable);
        }

        if (Subdomain == null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z"))
            throw new BillingException(BillingError.Unavailable);

        return new Uri($"https://{Subdomain}.chargify.com/");
    }
}
