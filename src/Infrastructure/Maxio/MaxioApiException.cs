using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio Advanced Billing API returns a non-success status.
/// Carries the upstream HTTP status and the API's error messages so callers
/// can map failures onto their own HTTP responses.
/// </summary>
public class MaxioApiException : Exception
{
    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? message = null)
        : base(message ?? (errors.Count > 0 ? string.Join(" ", errors) : $"Maxio API request failed with status {statusCode}."))
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public override string ToString() => $"{GetType().Name}: StatusCode={StatusCode}, Errors=[{string.Join("; ", Errors)}]";
}