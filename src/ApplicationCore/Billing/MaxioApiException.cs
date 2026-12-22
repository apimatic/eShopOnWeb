using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Thrown when the Maxio API returns an error response or cannot be reached.
/// </summary>
public class MaxioApiException : Exception
{
    /// <summary>
    /// HTTP status code returned by Maxio, or 0 when the request never completed
    /// (DNS failure, timeout, etc.).
    /// </summary>
    public int StatusCode { get; }

    /// <summary>Error messages reported by Maxio (or describing the transport failure).</summary>
    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, Exception? innerException = null)
        : base($"Maxio API call failed with status {statusCode}: {string.Join(" ", errors)}", innerException)
    {
        StatusCode = statusCode;
        Errors = errors;
    }
}