using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request: answered as an HTTP status with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner) => StatusCode = statusCode;

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
}

/// <summary>Mindbody answered with a 4xx whose meaning is in <see cref="Code"/>/<see cref="Reason"/>.</summary>
public sealed class MindbodyRefusal : Exception
{
    public HttpStatusCode Status { get; }
    public string? Code { get; }
    public string Reason { get; }

    public MindbodyRefusal(HttpStatusCode status, string? code, string reason, Exception? inner = null)
        : base($"Mindbody refused ({(int)status} {code}): {reason}", inner)
    {
        Status = status;
        Code = code;
        Reason = reason;
    }

    public StudioException ToStudioException()
    {
        int status = (int)Status;
        // Our credentials/quota are not the caller's fault.
        if (status is 401 or 403) return new StudioException(502, "The studio system rejected the app's credentials.", this);
        if (status == 429) return new StudioException(503, "The studio system is busy, try again shortly.", this);
        if (status == 404) return new StudioException(404, Reason, this);
        if (status is >= 400 and < 500) return new StudioException(409, Reason, this);   // the studio refused the request in the state it is in
        return new StudioException(502, "The studio system could not process the request.", this);
    }
}

/// <summary>No usable Mindbody answer (timeout, connection failure, 5xx, unreadable body): the outcome of a write is unknown.</summary>
public sealed class MindbodyUnknownException : Exception
{
    public MindbodyUnknownException(string message, Exception? inner = null) : base(message, inner) { }
}
