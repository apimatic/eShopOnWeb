using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        // Validate on first use so missing billing configuration doesn't break checkout.
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new BillingException(BillingFailure.Unavailable);

        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) || Uri.CheckHostName(Subdomain) != UriHostNameType.Dns || Subdomain.Contains('.'))
                throw new BillingException(BillingFailure.Unavailable);

            address = $"https://{Subdomain}.chargify.com";
        }

        // A relative request must retain the whole configured path prefix.
        if (!Uri.TryCreate(address.EndsWith('/') ? address : address + "/", UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp))
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new BillingException(BillingFailure.Unavailable);

        return uri;
    }
}
