using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Represents a non-success response from the Billing API. Keeps the status and the
/// API-provided error strings; never carries credentials or request secrets.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;
    public bool IsDuplicate =>
        StatusCode == HttpStatusCode.Conflict
        || Errors.Any(e => e.Contains("Duplicate", StringComparison.OrdinalIgnoreCase)
            || e.Contains("already been taken", StringComparison.OrdinalIgnoreCase));

    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string path)
        : base(BuildMessage(statusCode, errors, path))
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors, string path)
    {
        var detail = errors.Count == 0 ? "no detail returned" : string.Join("; ", errors);
        return $"Maxio API request '{path}' failed with {(int)statusCode} {statusCode}: {detail}";
    }
}
