using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A non-success response from the Maxio Billing API.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    /// <summary>
    /// The HTTP status code returned by the Maxio API.
    /// </summary>
    public int StatusCode { get; }

    /// <summary>
    /// The error messages reported by the Maxio API, when present.
    /// </summary>
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The Maxio API rejected a request because a request carrying the same
/// uniqueness_token was already received within the duplicate-prevention window
/// (HTTP 409 Conflict). The earlier request was received and responded to, but its
/// outcome cannot be assumed — callers should reconcile state before deciding
/// whether the operation actually took effect.
/// </summary>
public class MaxioDuplicateSubmissionException : MaxioApiException
{
    public MaxioDuplicateSubmissionException(IReadOnlyList<string> errors, string message)
        : base(409, errors, message)
    {
    }
}