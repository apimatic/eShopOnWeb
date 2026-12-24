using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? BaseUrl { get; set; }
    public string? ProductFamilyHandle { get; set; }

    // Validate on use so an unconfigured billing integration doesn't disable checkout.
    internal Uri GetBaseAddress()
    {
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Contains('.') ||
                Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
                throw new BillingException(BillingFailure.Unavailable);

            address = $"https://{Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new BillingException(BillingFailure.Unavailable);

        return uri;
    }
}
