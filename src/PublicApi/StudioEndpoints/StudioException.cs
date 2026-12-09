using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The app (or the studio) cannot carry out a request. Carries the HTTP status the endpoint answers with
/// and a reason that is safe to show the caller.
/// </summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string message, Exception? inner = null, bool transport = false)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Transport = transport;
    }

    public int StatusCode { get; }

    /// <summary>True when the studio gave no usable answer, so a write may or may not have happened.</summary>
    public bool Transport { get; }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
}
