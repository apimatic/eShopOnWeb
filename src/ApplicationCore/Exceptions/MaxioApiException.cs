using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Raised when Maxio rejects a request. Carries the HTTP status code and the
/// (already sanitized by Maxio) validation messages so callers can make an
/// informed decision without leaking credentials or raw response bodies.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IEnumerable<string>? errors = null, string? message = null)
        : base(message ?? $"Maxio API request failed with status {statusCode}.")
    {
        StatusCode = statusCode;
        Errors = errors?.Where(e => !string.IsNullOrWhiteSpace(e)).ToList().AsReadOnly()
                 ?? Array.Empty<string>().ToList().AsReadOnly();
    }

    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }
}
