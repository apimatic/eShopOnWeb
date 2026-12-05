using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out the request: answered as a 4xx with the reason as message.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
        => StatusCode = statusCode;

    public static StudioException BadRequest(string m) => new(400, m);
    public static StudioException NotFound(string m) => new(404, m);
    public static StudioException Conflict(string m) => new(409, m);
}

/// <summary>A write whose connection failed or timed out: the studio may or may not have acted.</summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string message, Exception? inner = null) : base(424, message, inner) { }
}
