using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Raised when Maxio Advanced Billing returns a non-success HTTP response.
/// The response body is retained for diagnostics/logging and is not intended
/// to be returned verbatim to API callers.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string responseBody)
        : base($"Maxio Advanced Billing request failed with HTTP {(int)statusCode} ({statusCode}).")
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }
    public string ResponseBody { get; }

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;

    /// <summary>
    /// Maxio enforces a unique constraint on customer/subscription references and
    /// reports violations as HTTP 422 with a "must be unique" error.
    /// </summary>
    public bool IsDuplicateReference =>
        StatusCode == HttpStatusCode.UnprocessableEntity &&
        ResponseBody.Contains("must be unique", StringComparison.OrdinalIgnoreCase);
}