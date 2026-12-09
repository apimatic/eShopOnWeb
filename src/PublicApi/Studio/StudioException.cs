using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request. Carries the 4xx status and the reason that
/// <see cref="Middleware.ExceptionMiddleware"/> writes to the caller.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }
    public int? RetryAfterSeconds { get; init; }

    public StudioException(int statusCode, string reason, string? code = null, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public static StudioException BadRequest(string reason) => new((int)HttpStatusCode.BadRequest, reason);
    public static StudioException NotFound(string reason) => new((int)HttpStatusCode.NotFound, reason);
    public static StudioException Conflict(string reason) => new((int)HttpStatusCode.Conflict, reason);
}

/// <summary>Mindbody answered with a 4xx: the request was understood and refused.</summary>
public sealed class MindbodyRefusedException : StudioException
{
    public int MindbodyStatus { get; }

    public MindbodyRefusedException(int mindbodyStatus, string reason, string? code, Exception? inner = null)
        : base(422, reason, code, inner)
    {
        MindbodyStatus = mindbodyStatus;
    }
}

/// <summary>
/// Mindbody could not be reached, timed out, answered 5xx or answered with a body we cannot read.
/// For a write the outcome is unknown: the write may have landed.
/// </summary>
public sealed class MindbodyUnavailableException : StudioException
{
    public MindbodyUnavailableException(string reason, Exception? inner = null)
        : base(424, reason, "MindbodyUnavailable", inner)
    {
    }
}
