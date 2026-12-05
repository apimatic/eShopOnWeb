using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a studio request; answered with <see cref="StatusCode"/> and the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string reason) => new((int)HttpStatusCode.BadRequest, reason);
    public static StudioException NotFound(string reason) => new((int)HttpStatusCode.NotFound, reason);
    public static StudioException Conflict(string reason) => new((int)HttpStatusCode.Conflict, reason);
    public static StudioException Unprocessable(string reason) => new(422, reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) => new((int)HttpStatusCode.ServiceUnavailable, reason, inner);
}

/// <summary>Mindbody answered a 4xx with a stated meaning: it refused this call.</summary>
public class StudioRefusalException : Exception
{
    public int MindbodyStatus { get; }
    public string? Code { get; }

    public StudioRefusalException(int mindbodyStatus, string message, string? code, Exception? inner = null) : base(message, inner)
    {
        MindbodyStatus = mindbodyStatus;
        Code = code;
    }
}

/// <summary>A write whose connection failed (or answered 5xx / unreadable): Mindbody may have acted.</summary>
public class StudioUnknownOutcomeException : Exception
{
    public StudioUnknownOutcomeException(string message, Exception? inner = null) : base(message, inner) { }
}
