using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the app cannot carry out. Carries the HTTP status and the reason given to the caller.</summary>
public class StudioException : Exception
{
    public int Status { get; }

    public StudioException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
    public static StudioException Unprocessable(string reason) => new(422, reason);
}

/// <summary>
/// A write whose connection failed (or whose answer was unreadable) after Mindbody may have acted.
/// The write's own catch settles the outcome by re-reading before replying.
/// </summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(Exception inner)
        : base(503, "The studio did not confirm the request in time. Please try again.", inner) { }
}
