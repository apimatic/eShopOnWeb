using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; the endpoint answers with this status and reason.</summary>
public class StudioFailure : Exception
{
    public int Status { get; }
    public StudioFailure(int status, string reason, Exception? inner = null) : base(reason, inner) => Status = status;

    public static StudioFailure BadRequest(string reason) => new(400, reason);
    public static StudioFailure Invalid(string reason) => new(422, reason);
    public static StudioFailure NotFound(string reason) => new(404, reason);
    public static StudioFailure Forbidden(string reason) => new(403, reason);
    public static StudioFailure Conflict(string reason) => new(409, reason);
    public static StudioFailure Unavailable(string reason, Exception? inner = null) => new(503, reason, inner);
}

/// <summary>The provider answered with a 4xx refusal.</summary>
public class ProviderRefusedException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string? Code { get; }
    public string? ReasonCode { get; }
    public string? ProviderMessage { get; }

    public ProviderRefusedException(HttpStatusCode status, string? code, string? reasonCode, string? message, Exception inner)
        : base($"Mindbody refused the request ({(int)status} {code})", inner)
    {
        StatusCode = status;
        Code = code;
        ReasonCode = reasonCode;
        ProviderMessage = message;
    }
}

/// <summary>
/// No usable answer (timeout, connection failure, 5xx, unreadable 2xx): on a write the provider may have acted.
/// </summary>
public class ProviderUnknownException : Exception
{
    public ProviderUnknownException(string message, Exception inner) : base(message, inner) { }
}
