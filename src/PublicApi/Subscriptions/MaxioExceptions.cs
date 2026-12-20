using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The <c>Maxio:</c> configuration section is missing or incomplete.
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// A Maxio API call failed. Carries the HTTP status and the API error messages so
/// the caller gets an actionable answer instead of an opaque 500.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message, IReadOnlyList<string>? errors = null)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public bool HasErrorContaining(string fragment) =>
        Errors.Any(e => e.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The requested plan handle is not a subscribeable product in the configured family.
/// </summary>
public class MaxioPlanNotFoundException : Exception
{
    public MaxioPlanNotFoundException(string message) : base(message)
    {
    }
}
