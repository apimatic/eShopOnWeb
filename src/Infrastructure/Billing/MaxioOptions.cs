using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new BillingException(BillingFailure.NotConfigured);
        }

        if (!string.IsNullOrEmpty(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) &&
                (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)) &&
                string.IsNullOrEmpty(address.UserInfo) && string.IsNullOrEmpty(address.Query) &&
                string.IsNullOrEmpty(address.Fragment))
            {
                return address;
            }

            throw new BillingException(BillingFailure.NotConfigured);
        }

        if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            throw new BillingException(BillingFailure.NotConfigured);
        }

        return new Uri($"https://{Subdomain}.chargify.com/");
    }
}
