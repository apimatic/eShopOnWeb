using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// A request the app cannot carry out, with the HTTP status and caller-safe reason to answer with.
/// <see cref="FromProvider"/> marks failures of a Mindbody call (refusal, transport, timeout): for a write, the
/// outcome may be unknown and is settled by looking at Mindbody's record.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public bool FromProvider { get; }

    public StudioException(int statusCode, string message, bool fromProvider = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        FromProvider = fromProvider;
    }

    public static StudioException BadRequest(string m) => new(400, m);
    public static StudioException NotFound(string m) => new(404, m);
    public static StudioException Conflict(string m) => new(409, m);
}
