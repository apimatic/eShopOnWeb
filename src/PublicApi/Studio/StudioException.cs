using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>An answer the app gives when it cannot carry out a studio request: a 4xx (or 5xx for studio trouble) with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public string Reason { get; }

    public StudioException(int statusCode, string code, string reason, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
        Reason = reason;
    }

    public static StudioException BadRequest(string code, string reason) => new(400, code, reason);
    public static StudioException NotFound(string code, string reason) => new(404, code, reason);
    public static StudioException Conflict(string code, string reason) => new(409, code, reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) => new(503, "StudioUnavailable", reason, inner);
}

/// <summary>A studio write whose connection failed after Mindbody may have acted; the caller must settle it by re-reading.</summary>
public class OutcomeUnknownException : Exception
{
    public OutcomeUnknownException(Exception inner) : base("The studio did not confirm the write.", inner) { }
}
