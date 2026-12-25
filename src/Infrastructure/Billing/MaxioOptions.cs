using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Length > 63 ||
                !System.Text.RegularExpressions.Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]+\z"))
                throw new BillingException(BillingError.Unavailable);

            address = $"https://{Subdomain}.chargify.com";
        }

        // Preserve an override's path prefix when resolving relative resource paths.
        if (!address.EndsWith('/')) address += "/";
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new BillingException(BillingError.Unavailable);

        return uri;
    }
}
