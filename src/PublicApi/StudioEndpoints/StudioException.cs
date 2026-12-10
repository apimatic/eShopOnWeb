using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio integration cannot carry out a request. <see cref="Status"/> is the HTTP status the endpoint answers
/// with, <see cref="Code"/> a stable machine-readable reason and the message a caller-safe explanation.
/// </summary>
public sealed class StudioException : Exception
{
    public int Status { get; }
    public string Code { get; }

    public StudioException(int status, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
    }

    public static StudioException BadRequest(string code, string message) => new(400, code, message);
    public static StudioException NotFound(string code, string message) => new(404, code, message);
    public static StudioException Conflict(string code, string message) => new(409, code, message);
    public static StudioException Unprocessable(string code, string message) => new(422, code, message);
    public static StudioException Upstream(string code, string message, Exception? inner = null) => new(502, code, message, inner);
}
