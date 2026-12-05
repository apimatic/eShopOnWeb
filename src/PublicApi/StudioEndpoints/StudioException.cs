using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The application cannot carry out a request: answered as a 4xx/5xx with a reason.</summary>
public class StudioException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public StudioException(HttpStatusCode statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string message) => new(HttpStatusCode.BadRequest, message);
    public static StudioException NotFound(string message) => new(HttpStatusCode.NotFound, message);
    public static StudioException Conflict(string message) => new(HttpStatusCode.Conflict, message);
}

/// <summary>What Mindbody answered, or that nothing usable came back.</summary>
public class MindbodyException : Exception
{
    /// <summary>The HTTP status, null when no response was received.</summary>
    public HttpStatusCode? Status { get; }
    public string? Code { get; }
    public string? ReasonCode { get; }
    /// <summary>True when the connection failed or timed out: a write may still have landed.</summary>
    public bool NoResponse { get; }

    public MindbodyException(string message, HttpStatusCode? status, string? code, string? reasonCode, bool noResponse, Exception? inner)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        ReasonCode = reasonCode;
        NoResponse = noResponse;
    }

    /// <summary>A refusal of the call (4xx) as opposed to a failure of the provider.</summary>
    public bool IsRefusal => Status is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError;
    /// <summary>
    /// A write may have landed: no answer, a 5xx, or a 2xx whose body could not be read.
    /// </summary>
    public bool OutcomeUnknown => NoResponse || Status >= HttpStatusCode.InternalServerError
        || Status is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices;

    public bool IsAuthRefusal => Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
}
