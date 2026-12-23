using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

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
            throw MaxioException.MissingConfiguration();
        }

        if (string.IsNullOrEmpty(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Contains('.') ||
                Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
            {
                throw MaxioException.MissingConfiguration();
            }

            return new Uri($"https://{Subdomain}.chargify.com/");
        }

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) ||
            (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp) ||
            address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0)
        {
            throw MaxioException.MissingConfiguration();
        }

        return address;
    }
}
