using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        var url = BaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Contains('.') ||
                Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
            {
                throw new BillingException(BillingFailure.Unavailable);
            }

            url = $"https://{Subdomain}.chargify.com";
        }

        // Keep a configured path prefix when resolving relative API routes.
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle) ||
            !Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var address) ||
            address.Scheme is not ("https" or "http") || address.UserInfo != "" ||
            address.Query != "" || address.Fragment != "")
        {
            throw new BillingException(BillingFailure.Unavailable);
        }

        return address;
    }
}
