using System;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        var url = BaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            if (!Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,62}\z"))
                throw new BillingException(BillingFailure.Unavailable);

            url = $"https://{Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new BillingException(BillingFailure.Unavailable);

        return uri;
    }
}
