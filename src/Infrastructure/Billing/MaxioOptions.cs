using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new MaxioException(MaxioError.Configuration);

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
                && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
                return address;

            throw new MaxioException(MaxioError.Configuration);
        }

        if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Contains('.')
            || Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
            throw new MaxioException(MaxioError.Configuration);

        return new Uri($"https://{Subdomain}.chargify.com/");
    }
}
