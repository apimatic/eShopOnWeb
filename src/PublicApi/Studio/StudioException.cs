using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out. The exception middleware turns it into the given status with the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string m) => new(400, m);
    public static StudioException NotFound(string m) => new(404, m);
    public static StudioException Conflict(string m) => new(409, m);
    public static StudioException Unprocessable(string m) => new(422, m);
    public static StudioException Unavailable(string m, Exception? inner = null) => new(503, m, inner);
}

/// <summary>A Mindbody write whose connection failed after it may have been carried out.</summary>
public class AmbiguousWriteException : Exception
{
    public AmbiguousWriteException(Exception inner) : base("The outcome of the Mindbody write is unknown.", inner) { }
}
