using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A failed call to the billing API. <see cref="StatusCode"/> is null when no usable response arrived.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(string message, HttpStatusCode? statusCode, IReadOnlyList<string>? errors = null,
        Exception? innerException = null) : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public HttpStatusCode? StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
}
