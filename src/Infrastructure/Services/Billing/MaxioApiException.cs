using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Services.Billing;

/// <summary>
/// A non-success response from the Maxio Advanced Billing API.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message, IReadOnlyList<string>? errors = null, string? responseBody = null)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }

    /// <summary>
    /// Individual error messages parsed from the Maxio error payload
    /// ({"errors": [...]} or nested attribute error objects), when present.
    /// </summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>
    /// Raw response body, for diagnostics. Never contains credentials.
    /// </summary>
    public string? ResponseBody { get; }

    public override string ToString()
    {
        var details = Errors.Count > 0 ? " Errors: " + string.Join(" | ", Errors) : string.Empty;
        return $"{GetType().Name}: {(int)StatusCode} {Message}.{details}";
    }
}