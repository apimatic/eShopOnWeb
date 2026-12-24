using System;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new BillingException(BillingFailure.Unavailable);

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z"))
                throw new BillingException(BillingFailure.Unavailable);

            return new Uri($"https://{Subdomain}.chargify.com");
        }

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) ||
            (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp) ||
            address.UserInfo != "" || address.Query != "" || address.Fragment != "")
            throw new BillingException(BillingFailure.Unavailable);

        return address;
    }
}
