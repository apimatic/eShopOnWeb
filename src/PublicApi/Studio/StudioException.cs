using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request: answered with <see cref="StatusCode"/> and the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) => new(503, reason, inner);
}

/// <summary>A write's connection failed after Mindbody may have acted. Settled by the caller with a re-read.</summary>
public class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(Exception inner) : base("The studio did not confirm the outcome.", inner) { }
}
