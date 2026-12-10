using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the app cannot carry out: surfaced by the ExceptionMiddleware as a status plus a reason.</summary>
public class StudioException : Exception
{
    public HttpStatusCode Status { get; }

    public StudioException(HttpStatusCode status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }

    public static StudioException BadRequest(string reason) => new(HttpStatusCode.BadRequest, reason);
    public static StudioException NotFound(string reason) => new(HttpStatusCode.NotFound, reason);
    public static StudioException Conflict(string reason) => new(HttpStatusCode.Conflict, reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) => new(HttpStatusCode.ServiceUnavailable, reason, inner);
}

/// <summary>Mindbody answered with a 4xx the caller can act on (class full, unknown id, ...).</summary>
public sealed class MindbodyRefusedException : StudioException
{
    public string? Code { get; }

    public MindbodyRefusedException(HttpStatusCode status, string? code, string reason, Exception? inner = null)
        : base(status, reason, inner)
    {
        Code = code;
    }
}

/// <summary>A write whose connection failed (or whose answer was unreadable) after Mindbody may have acted.</summary>
public sealed class MindbodyUnknownOutcomeException : StudioException
{
    public MindbodyUnknownOutcomeException(string reason, Exception? inner = null)
        : base(HttpStatusCode.ServiceUnavailable, reason, inner)
    {
    }
}
