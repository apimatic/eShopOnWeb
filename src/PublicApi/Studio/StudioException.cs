using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request. Carries the HTTP status and a reason for the caller.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public StudioException(int status, string reason, Exception? inner = null) : base(reason, inner) => Status = status;

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
    public static StudioException Unprocessable(string reason) => new(422, reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) => new(503, reason, inner);
}

/// <summary>A write whose connection failed after Mindbody may have acted: the outcome is not known yet.</summary>
public sealed class StudioAmbiguousWriteException : Exception
{
    public StudioAmbiguousWriteException(string message, Exception inner) : base(message, inner) { }
}
