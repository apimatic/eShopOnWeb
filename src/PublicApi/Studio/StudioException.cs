using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio request cannot be carried out; carries the HTTP status and a reason for the caller.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public bool Retryable { get; }

    public StudioException(int statusCode, string code, string reason, bool retryable = false, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
        Retryable = retryable;
    }

    public static StudioException BadRequest(string reason) => new(400, "BadRequest", reason);
    public static StudioException NotFound(string reason) => new(404, "NotFound", reason);
    public static StudioException Conflict(string reason, bool retryable = false) => new(409, "Conflict", reason, retryable);
    public static StudioException Unprocessable(string reason) => new(422, "Unprocessable", reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) => new(503, "StudioUnavailable", reason, true, inner);
}

/// <summary>A Mindbody write whose connection failed (or whose answer was unreadable): it may have been carried out.</summary>
public class StudioUnknownOutcomeException : Exception
{
    /// <summary>True when the studio answered 2xx but the body could not be read: the write was carried out.</summary>
    public bool Answered2xx { get; }

    public StudioUnknownOutcomeException(string message, Exception? inner, bool answered2xx = false) : base(message, inner)
    {
        Answered2xx = answered2xx;
    }
}
