using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The application cannot carry out a request. Becomes an HTTP status with a reason
/// (see <see cref="Middleware.ExceptionMiddleware"/>).
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Reason { get; }

    public StudioException(int statusCode, string reason, string message) : base(message)
    {
        StatusCode = statusCode;
        Reason = reason;
    }
}

/// <summary>Mindbody answered a call with an error status (Case B error, plus its Code/ReasonCode).</summary>
public sealed class MindbodyRefusalException : Exception
{
    public int HttpStatus { get; }
    public string? Code { get; }
    public string? ReasonCode { get; }

    public MindbodyRefusalException(int httpStatus, string? code, string? reasonCode, string message) : base(message)
    {
        HttpStatus = httpStatus;
        Code = code;
        ReasonCode = reasonCode;
    }
}

/// <summary>A write may or may not have reached Mindbody: its connection failed, timed out or was unreadable.</summary>
public sealed class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(string message, Exception? inner) : base(message, inner) { }
}
