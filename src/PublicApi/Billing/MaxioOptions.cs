using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress()
    {
        // openapi.yaml servers: https://{site}.chargify.com
        var url = BaseUrl;
        if (string.IsNullOrEmpty(url))
        {
            if (string.IsNullOrEmpty(Subdomain) || Uri.CheckHostName(Subdomain) != UriHostNameType.Dns ||
                Subdomain.Contains('.'))
                return null;
            url = $"https://{Subdomain}.chargify.com";
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri : null;
    }
}

internal sealed class MaxioException : Exception
{
    public MaxioException(HttpStatusCode? statusCode = null, bool unavailable = false)
        : base("The billing provider did not return a usable response.")
    {
        StatusCode = statusCode;
        Unavailable = unavailable || statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout;
    }

    public HttpStatusCode? StatusCode { get; }
    public bool Unavailable { get; }
}
