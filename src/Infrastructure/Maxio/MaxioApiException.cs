using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Represents a non-success response from the Maxio Advanced Billing API.
/// The upstream message is retained for diagnostics but callers should treat it
/// as untrusted text and never surface it verbatim to end users.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message, string? responseBody = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }

    public string? ResponseBody { get; }

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;
}
