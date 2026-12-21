using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// An error returned by the Maxio API. The upstream status code is preserved
/// so endpoints can distinguish bad requests from an unavailable biller.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string path, string message, string responseBody)
        : base(message)
    {
        StatusCode = statusCode;
        Path = path;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }
    public string Path { get; }
    public string ResponseBody { get; }
    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;
}
