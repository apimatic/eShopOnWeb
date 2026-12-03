using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out: becomes an HTTP status plus a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public StudioException(int statusCode, string code, string reason, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public static StudioException BadRequest(string reason) => new(400, "bad_request", reason);
    public static StudioException NotFound(string reason) => new(404, "not_found", reason);
    public static StudioException Conflict(string code, string reason) => new(409, code, reason);
    public static StudioException Unprocessable(string code, string reason) => new(422, code, reason);
}

/// <summary>A write whose connection failed after Mindbody may have acted: the caller settles it by re-reading.</summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string reason, Exception? inner = null)
        : base(503, "outcome_unknown", reason, inner) { }
}
