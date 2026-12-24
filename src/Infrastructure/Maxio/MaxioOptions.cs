using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    // Validate only when billing is used: an unconfigured site can still run the store.
    internal Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new BillingException(BillingFailure.Unavailable);

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) &&
                address.Scheme is "https" or "http" && address.UserInfo.Length == 0 &&
                address.Query.Length == 0 && address.Fragment.Length == 0)
                return address;

            throw new BillingException(BillingFailure.Unavailable);
        }

        if (Subdomain.Contains('.') || Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
            throw new BillingException(BillingFailure.Unavailable);

        return new Uri($"https://{Subdomain}.chargify.com");
    }
}
