using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// An error returned by the Maxio Advanced Billing API. Details are safe to
/// surface to callers; credentials and request bodies never are.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? message = null)
        : base(message ?? string.Join("; ", errors.Take(3)))
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// Maxio rejected a request carrying a uniqueness token that was already used.
/// The caller should reconcile against Maxio rather than assume failure.
/// </summary>
public sealed class MaxioDuplicateSubmissionException : MaxioApiException
{
    public MaxioDuplicateSubmissionException()
        : base(HttpStatusCode.Conflict, new[] { "DuplicatePrevention::DuplicateSubmissionError" },
            "The billing request was already submitted with this uniqueness token.")
    {
    }
}
