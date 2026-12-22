using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A non-success response from the Maxio Advanced Billing API. The upstream status code and
/// error messages are preserved so callers can react (e.g. treat a duplicate-reference 422 as
/// "already exists") and the exception middleware can propagate an appropriate HTTP status.
/// </summary>
public class MaxioApiException : Exception
{
    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = (int)statusCode;
        Errors = errors;
    }

    /// <summary>True when Maxio rejected the request because a unique reference value is already taken.</summary>
    public bool IsDuplicateReference =>
        StatusCode == (int)HttpStatusCode.UnprocessableEntity &&
        Errors.Any(e => e.Contains("must be unique", StringComparison.OrdinalIgnoreCase));

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors)
    {
        var details = errors.Count > 0 ? string.Join("; ", errors) : statusCode.ToString();
        return $"Maxio API returned {(int)statusCode}: {details}";
    }
}