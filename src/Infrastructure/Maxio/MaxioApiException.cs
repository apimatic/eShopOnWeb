using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Raised when the Billing API returns a non-success response. The raw response
/// body is kept out of <see cref="Exception.Message"/> so it cannot leak into
/// API responses or logs by accident.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string? responseBody, Exception? innerException = null)
        : base($"The billing provider returned {(int)statusCode} ({statusCode}).", innerException)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }

    public string? ResponseBody { get; }
}