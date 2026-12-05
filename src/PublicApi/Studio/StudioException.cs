using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// A request the studio integration cannot carry out. <see cref="StatusCode"/> is the HTTP status the
/// endpoint answers with (4xx when the request cannot be carried out, 5xx when the studio is unavailable).
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }

    /// <summary>True when no usable answer came back from Mindbody, so a write may or may not have landed.</summary>
    public bool IsTransportFailure { get; }

    public StudioException(int statusCode, string message, string? code = null, bool isTransportFailure = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        IsTransportFailure = isTransportFailure;
    }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
    public static StudioException Unprocessable(string message) => new(422, message);
}
