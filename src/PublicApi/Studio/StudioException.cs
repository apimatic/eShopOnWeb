using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; the middleware answers with <see cref="StatusCode"/> and the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }

    public StudioException(int statusCode, string message, string? code = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
}

/// <summary>The write may or may not have reached Mindbody; the caller must settle it by re-reading.</summary>
public class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(int statusCode, string message, Exception inner)
        : base(statusCode, message, null, inner) { }
}
