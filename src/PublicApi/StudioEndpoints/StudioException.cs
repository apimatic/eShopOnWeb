using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a studio request: <see cref="StatusCode"/> and a reason for the caller.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
    public static StudioException Unprocessable(string reason) => new(422, reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) => new(503, reason, inner);
}
