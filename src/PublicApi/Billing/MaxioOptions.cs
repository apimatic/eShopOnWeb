using System;
using System.Text.RegularExpressions;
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
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw ConfigurationError();
        }

        if (!string.IsNullOrEmpty(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
                && address.Scheme is "https" or "http"
                && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
            {
                return address;
            }

            throw ConfigurationError();
        }

        if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
        {
            throw ConfigurationError();
        }

        return new Uri($"https://{Subdomain}.chargify.com");
    }

    private static MaxioException ConfigurationError() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is not configured correctly.");
}
