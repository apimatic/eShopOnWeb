using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetApiBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw ConfigurationError();
        }

        var address = BaseUrl;
        if (string.IsNullOrEmpty(address))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) ||
                !Uri.IsWellFormedUriString($"https://{Subdomain}.chargify.com", UriKind.Absolute) ||
                Uri.CheckHostName(Subdomain) != UriHostNameType.Dns || Subdomain.Contains('.'))
            {
                throw ConfigurationError();
            }

            address = $"https://{Subdomain}.chargify.com";
        }

        return Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0
            ? uri
            : throw ConfigurationError();
    }

    private static SubscriptionBillingException ConfigurationError() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is not configured.");
}
