using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new MaxioException(BillingFailure.Configuration);

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
                throw new MaxioException(BillingFailure.Configuration);

            return uri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Contains('.') ||
            Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
            throw new MaxioException(BillingFailure.Configuration);

        return new Uri($"https://{Subdomain}.chargify.com/");
    }
}
