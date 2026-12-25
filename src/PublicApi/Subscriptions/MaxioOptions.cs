using System;
using System.Net;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        if (!string.IsNullOrEmpty(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) &&
                (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)) &&
                address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
            {
                return address;
            }
        }
        else if (Uri.CheckHostName(Subdomain) == UriHostNameType.Dns &&
                 !Subdomain!.Contains('.') && !Subdomain.Contains('_'))
        {
            // OpenAPI servers: https://{site}.chargify.com
            return new Uri($"https://{Subdomain}.chargify.com");
        }

        throw new BillingUnavailableException("Maxio API address is not configured correctly.");
    }
}

internal sealed class BillingUnavailableException(string message) : Exception(message);

internal sealed class MaxioException(string operation, HttpStatusCode? status = null, bool validationError = false)
    : Exception("Maxio did not return a successful, usable response.")
{
    public string Operation { get; } = operation;
    public HttpStatusCode? Status { get; } = status;
    public bool ValidationError { get; } = validationError;
}
