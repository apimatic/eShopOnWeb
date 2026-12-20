using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// A non-success response from Maxio. Never contains credentials or full request payloads.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(
        HttpStatusCode statusCode,
        string method,
        string requestPath,
        IReadOnlyList<string> errors,
        string message)
        : base(message)
    {
        StatusCode = statusCode;
        Method = method;
        RequestPath = requestPath;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }
    public string Method { get; }
    public string RequestPath { get; }
    public IReadOnlyList<string> Errors { get; }
}
