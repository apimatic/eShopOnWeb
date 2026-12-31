using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A Maxio call that did not succeed. <see cref="StatusCode"/> is null when no usable response was received.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(string message, HttpStatusCode? statusCode, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public HttpStatusCode? StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>Maxio validated the request and refused it.</summary>
    public bool IsRejection => StatusCode == HttpStatusCode.UnprocessableEntity;

    /// <summary>The request may or may not have taken effect.</summary>
    public bool IsOutcomeUnknown => StatusCode is null || (int)StatusCode >= 500;
}
