using System;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    // Validate on use so unrelated commerce endpoints don't need billing credentials.
    internal Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new BillingException(BillingFailure.Unavailable);

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z"))
                throw new BillingException(BillingFailure.Unavailable);

            return new Uri($"https://{Subdomain}.chargify.com/");
        }

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) ||
            (address.Scheme != Uri.UriSchemeHttps && !(address.IsLoopback && address.Scheme == Uri.UriSchemeHttp)) ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new BillingException(BillingFailure.Unavailable);

        return address;
    }
}
