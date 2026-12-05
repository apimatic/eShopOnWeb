using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out a request: answered with <see cref="StatusCode"/> and the message as the reason.</summary>
public class StudioException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public StudioException(HttpStatusCode statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write may have been processed by the studio: its outcome is unknown and must be settled by a re-read.</summary>
public class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(string message, Exception inner) : base(message, inner) { }
}
