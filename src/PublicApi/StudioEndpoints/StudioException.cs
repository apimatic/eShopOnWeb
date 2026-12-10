using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>An outcome the app can't carry out, with the HTTP status and caller-safe reason to answer with.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public string Reason { get; }
    public int? RetryAfterSeconds { get; }

    public StudioException(int statusCode, string code, string reason, Exception? inner = null, int? retryAfterSeconds = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
        Reason = reason;
        RetryAfterSeconds = retryAfterSeconds;
    }

    public static StudioException BadRequest(string code, string reason) => new(400, code, reason);
    public static StudioException NotFound(string code, string reason) => new(404, code, reason);
    public static StudioException Conflict(string code, string reason) => new(409, code, reason);
    public static StudioException Unprocessable(string code, string reason) => new(422, code, reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) =>
        new(503, "studio_unavailable", reason, inner, 5);
}

/// <summary>A write whose connection failed after the provider may have acted. Settled by the caller.</summary>
public class AmbiguousWriteException : Exception
{
    public AmbiguousWriteException(Exception inner) : base("The studio did not confirm the request.", inner) { }
}
