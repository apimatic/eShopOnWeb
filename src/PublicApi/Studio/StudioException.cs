using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the application cannot carry out; always answered with a 4xx and a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public StudioException(int statusCode, string code, string reason, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public static StudioException BadRequest(string code, string reason) => new(400, code, reason);
    public static StudioException NotFound(string code, string reason) => new(404, code, reason);
    public static StudioException Conflict(string code, string reason) => new(409, code, reason);
    public static StudioException Refused(string code, string reason) => new(422, code, reason);
    /// <summary>The studio system or our staff login to it cannot be used right now (4xx by the task's rule).</summary>
    public static StudioException Unavailable(string reason, Exception? inner = null) => new(424, "studio_unavailable", reason, inner);
}
