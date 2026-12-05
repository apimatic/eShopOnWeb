using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>An outcome the app answers with a status and a reason (4xx for the caller's problem, 5xx when the studio can't be reached).</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public StudioException(HttpStatusCode statusCode, string message, Exception? inner = null)
        : this((int)statusCode, message, inner) { }
}

/// <summary>A write was sent and the connection failed: Mindbody may or may not have acted.</summary>
public sealed class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(Exception inner)
        : base(HttpStatusCode.ServiceUnavailable, "The studio did not confirm the request in time; please try again.", inner) { }
}
