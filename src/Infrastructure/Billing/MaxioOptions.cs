using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
                && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
            {
                return address;
            }
        }
        else if (Subdomain is { Length: > 0 and <= 63 } && !Subdomain.Contains('.')
            && Uri.CheckHostName(Subdomain) == UriHostNameType.Dns)
        {
            return new Uri($"https://{Subdomain}.chargify.com");
        }

        throw new BillingException(BillingFailure.Unavailable);
    }
}
