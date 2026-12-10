using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A failure to carry out a studio request, with the HTTP status and a caller-safe reason.</summary>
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
}
