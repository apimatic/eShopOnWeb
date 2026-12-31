using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address) && Uri.CheckHostName(Subdomain) == UriHostNameType.Dns)
        {
            address = $"https://{Subdomain}.chargify.com/";
        }

        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle)
            || !Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new BillingException(StatusCodes.Status503ServiceUnavailable, "Subscription billing is not configured.");
        }

        return uri;
    }
}
