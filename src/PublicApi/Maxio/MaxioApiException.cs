using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>An unexpected response from Advanced Billing.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string path, string responseBody)
        : base($"Maxio API request {path} failed with {(int)statusCode} ({statusCode}).")
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }

    /// <summary>Truncated provider response, useful for diagnostics (never contains credentials).</summary>
    public string ResponseBody { get; }

    /// <summary>
    /// Maxio enforces site-wide uniqueness on customer and subscription references.
    /// A racing create can therefore lose against another request with the same reference.
    /// </summary>
    public bool IsDuplicateReference =>
        (StatusCode == HttpStatusCode.UnprocessableEntity || StatusCode == HttpStatusCode.BadRequest || StatusCode == HttpStatusCode.Conflict)
        && ResponseBody.Contains("reference", StringComparison.OrdinalIgnoreCase)
        && (ResponseBody.Contains("unique", StringComparison.OrdinalIgnoreCase)
            || ResponseBody.Contains("taken", StringComparison.OrdinalIgnoreCase)
            || ResponseBody.Contains("already", StringComparison.OrdinalIgnoreCase));
}
