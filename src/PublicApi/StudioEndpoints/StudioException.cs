using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the studio feature cannot carry out: becomes a 4xx answer with a reason.</summary>
public sealed class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public StudioException(int statusCode, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public static StudioException BadRequest(string code, string message) => new(400, code, message);
    public static StudioException NotFound(string code, string message) => new(404, code, message);
    public static StudioException Conflict(string code, string message) => new(409, code, message);
    public static StudioException Unprocessable(string code, string message) => new(422, code, message);
    /// <summary>Mindbody (or our link to it) could not answer: 424 Failed Dependency, a 4xx with a reason.</summary>
    public static StudioException Upstream(string code, string message, Exception? inner = null) => new(424, code, message, inner);
}

/// <summary>A write whose outcome is not known (the connection failed after the provider may have acted).</summary>
public sealed class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(Exception inner) : base("The outcome of the write is unknown.", inner) { }
}
