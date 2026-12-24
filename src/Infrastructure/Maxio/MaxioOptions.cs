using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new BillingException(BillingFailure.Unavailable);

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Contains('.') ||
                Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
                throw new BillingException(BillingFailure.Unavailable);

            return new Uri($"https://{Subdomain}.chargify.com/");
        }

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) ||
            address.Scheme is not ("https" or "http") || address.UserInfo != "" ||
            address.Query != "" || address.Fragment != "")
            throw new BillingException(BillingFailure.Unavailable);

        return address;
    }
}
